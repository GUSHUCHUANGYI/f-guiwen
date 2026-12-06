"""Isolated vector rendering and local font matching for outlined text."""
import contextlib
import base64
import hashlib
import json
import logging
import math
import os
import struct
from pathlib import Path
import sys
import time
import winreg
import zlib
try:
    import sqlite3
except ImportError:
    sqlite3 = None

sys.path.insert(0, str(Path(__file__).parent))
sys.path.insert(0, str(Path(__file__).with_name("fonttools.whl")))

import cv2
import numpy as np
from fontTools.pens.basePen import BasePen
from fontTools.ttLib import TTFont, TTCollection, TTLibError, newTable
from fontTools.ttLib.tables._g_l_y_f import Glyph
from PIL import Image

logging.getLogger("fontTools").setLevel(logging.ERROR)
_CACHE_ERRORS = (OSError, ValueError, TypeError, zlib.error) + ((sqlite3.Error,) if sqlite3 else ())


class FontFeatureCache:
    """Optional, bounded cache of derived coverage/masks; never stores fonts."""
    coverage_bytes = 0x110000 // 8
    max_glyphs = 256
    def __init__(self, folder):
        self.connection = None
        self.pending = 0
        self.hits = 0
        try:
            folder.mkdir(parents=True, exist_ok=True)
            if sqlite3 is None:
                return
            self.connection = sqlite3.connect(str(folder / 'glyph-features-v2.sqlite3'), timeout=0.1)
            self.connection.execute('PRAGMA auto_vacuum=INCREMENTAL')
            page_size = self.connection.execute('PRAGMA page_size').fetchone()[0]
            self.connection.execute('PRAGMA max_page_count=' + str(128 * 1024 * 1024 // page_size))
            self.connection.execute('PRAGMA synchronous=NORMAL')
            self.connection.execute('CREATE TABLE IF NOT EXISTS features (id TEXT PRIMARY KEY, touched INTEGER, usable INTEGER, coverage BLOB, glyphs BLOB)')
            self.connection.commit()
            self.trim()
        except _CACHE_ERRORS:
            self.disable()

    def disable(self):
        if self.connection is not None:
            try:
                self.connection.close()
            except Exception:
                pass
        self.connection = None

    @staticmethod
    def unpack(data, limit):
        decoder = zlib.decompressobj()
        result = decoder.decompress(data, limit + 1)
        if len(result) > limit or not decoder.eof or decoder.unused_data:
            raise ValueError('Invalid derived glyph cache')
        return result

    def get(self, key):
        if self.connection is None:
            return None
        try:
            row = self.connection.execute('SELECT usable,coverage,glyphs FROM features WHERE id=?', (key,)).fetchone()
            if row is None:
                return None
            usable = bool(row[0])
            coverage = self.unpack(row[1], self.coverage_bytes) if usable else b''
            if usable and len(coverage) != self.coverage_bytes:
                return None
            glyphs = json.loads(self.unpack(row[2], 4 * 1024 * 1024))
            if not isinstance(glyphs, dict) or len(glyphs) > self.max_glyphs:
                return None
            self.connection.execute('UPDATE features SET touched=? WHERE id=?', (time.time_ns(), key))
            self.pending += 1
            self.hits += 1
            return {'usable': usable, 'coverage': coverage, 'glyphs': glyphs}
        except _CACHE_ERRORS:
            return None

    def put(self, key, features):
        if self.connection is None:
            return
        try:
            glyphs = features['glyphs']
            while len(glyphs) > self.max_glyphs:
                del glyphs[next(iter(glyphs))]
            packed = zlib.compress(json.dumps(glyphs, separators=(',', ':')).encode('utf-8'), 1)
            self.connection.execute('INSERT OR REPLACE INTO features VALUES(?,?,?,?,?)',
                (key, time.time_ns(), int(features['usable']),
                 zlib.compress(features['coverage'], 1), packed))
            self.pending += 1
            if self.pending >= 32:
                self.connection.commit()
                self.pending = 0
        except _CACHE_ERRORS:
            self.disable()  # Cache failure must not lose a successful recognition.

    def trim(self):
        size = self.connection.execute('SELECT COALESCE(SUM(length(coverage)+length(glyphs)),0) FROM features').fetchone()[0]
        while size > 80 * 1024 * 1024:
            self.connection.execute('DELETE FROM features WHERE id IN (SELECT id FROM features ORDER BY touched LIMIT 64)')
            size = self.connection.execute('SELECT COALESCE(SUM(length(coverage)+length(glyphs)),0) FROM features').fetchone()[0]
        self.connection.commit()
        self.connection.execute('PRAGMA incremental_vacuum(1024)')

    def close(self):
        if self.connection is None:
            return
        try:
            self.connection.commit()
            self.trim()
        except _CACHE_ERRORS:
            pass
        finally:
            self.disable()


def read_json(path):
    return json.loads(Path(path).read_text("utf-8-sig"))


def write_json(path, value):
    path = Path(path)
    temporary = path.with_suffix(".new")
    temporary.write_text(json.dumps(value, ensure_ascii=True), "utf-8")
    temporary.replace(path)


def contours_for_paths(paths, scale):
    contours = []
    for path in paths:
        points = path["points"]
        if isinstance(points, str):
            points = np.fromstring(points, dtype=np.float64, sep=',')
            if not len(points) or len(points) % 6 or not np.all(np.isfinite(points)):
                raise ValueError('轮廓节点数据不完整。')
            points = points.reshape((-1, 3, 2))
        elif points and isinstance(points[0], (int, float)):
            if len(points) % 6:
                raise ValueError('轮廓节点数据不完整。')
            points = np.asarray(points, dtype=np.float64).reshape((-1, 3, 2))
        contour = []
        for index, point in enumerate(points):
            following = points[(index + 1) % len(points)]
            a, b, c, d = point[0], point[2], following[1], following[0]
            distance = sum(math.dist(left, right) for left, right in ((a, b), (b, c), (c, d)))
            steps = max(2, min(96, math.ceil(distance * scale / 3)))
            for fraction in np.linspace(0, 1, steps, endpoint=False):
                u = 1 - fraction
                contour.append([u**3*a[k] + 3*u*u*fraction*b[k] +
                                3*u*fraction*fraction*c[k] + fraction**3*d[k] for k in (0, 1)])
        if len(contour) >= 3:
            contours.append(np.asarray(contour, dtype=np.float64))
    return contours


def filled_contours(contours, bounds, scale, padding=4):
    left, top, right, bottom = bounds
    width = math.ceil((right-left)*scale) + 2*padding + 1
    height = math.ceil((top-bottom)*scale) + 2*padding + 1
    if width < 2 or height < 2 or width*height > 6_000_000:
        raise ValueError("轮廓尺寸超出本次还文范围，请分段选择。")
    winding = np.zeros((height, width), dtype=np.int16)
    for contour in contours:
        shifted = np.column_stack(((contour[:, 0]-left)*scale+padding,
                                   (top-contour[:, 1])*scale+padding))
        points = np.rint(shifted).astype(np.int32)
        layer = np.zeros((height, width), dtype=np.uint8)
        cv2.fillPoly(layer, [points], 1)
        area = np.sum(contour[:, 0]*np.roll(contour[:, 1], -1) -
                      np.roll(contour[:, 0], -1)*contour[:, 1])
        winding += layer.astype(np.int16) * (1 if area >= 0 else -1)
    return (winding != 0).astype(np.uint8)*255


def glyphs_in(node):
    if node.get("paths"):
        return [node]
    return [glyph for child in node["children"] for glyph in glyphs_in(child)]


def normalized(mask, width=72, height=96):
    ys, xs = np.nonzero(mask)
    if not len(xs):
        raise ValueError("选区包含空轮廓。")
    ink = mask[ys.min():ys.max()+1, xs.min():xs.max()+1]
    return cv2.resize(ink, (width, height), interpolation=cv2.INTER_AREA).astype(np.float32)/255


def glyph_mask(glyph):
    bounds = glyph["bounds"]
    scale = 96/max(0.01, bounds[1]-bounds[3])
    return normalized(filled_contours(contours_for_paths(glyph["paths"], scale), bounds, scale))


def render_scale(root):
    bounds = root['bounds']
    width, height = bounds[2] - bounds[0], bounds[1] - bounds[3]
    heights = [glyph['bounds'][1] - glyph['bounds'][3] for glyph in glyphs_in(root)]
    typical = float(np.median([value for value in heights if value > 0]))
    sampling_height = min(128, max(48, root.get('samplingHeight', 48)))
    return min(max(5, sampling_height / max(.01, typical)), 4096 / max(width, height), math.sqrt(4_000_000 / (width * height)))


def prepare(snapshot, folder):
    images = []
    for index, root in enumerate(snapshot["roots"]):
        bounds = root["bounds"]
        width, height = bounds[2]-bounds[0], bounds[1]-bounds[3]
        if width <= 0 or height <= 0:
            raise ValueError("选中轮廓没有可见文字。")
        scale = render_scale(root)
        padding = 16
        canvas = np.zeros((math.ceil(height*scale)+2*padding+1,
                           math.ceil(width*scale)+2*padding+1), dtype=np.uint8)
        for glyph in glyphs_in(root):
            contours = contours_for_paths(glyph["paths"], scale)
            # Paint a glyph-sized region instead of allocating an entire label
            # sized mask for every character in a dense outlined paragraph.
            box = glyph['bounds']
            x = max(0, math.floor((box[0] - bounds[0]) * scale) + padding - 2)
            y = max(0, math.floor((bounds[1] - box[1]) * scale) + padding - 2)
            right = min(canvas.shape[1] - 1, math.ceil((box[2] - bounds[0]) * scale) + padding + 2)
            bottom = min(canvas.shape[0] - 1, math.ceil((bounds[1] - box[3]) * scale) + padding + 2)
            local = [bounds[0] + (x - padding) / scale, bounds[1] - (y - padding) / scale,
                     bounds[0] + (right - padding) / scale, bounds[1] - (bottom - padding) / scale]
            mask = filled_contours(contours, local, scale, padding=0)
            h = min(mask.shape[0], canvas.shape[0] - y)
            w = min(mask.shape[1], canvas.shape[1] - x)
            canvas[y:y + h, x:x + w] |= mask[:h, :w]
        output = folder / f"outlines-{index}.png"
        Image.fromarray(255-canvas).save(output)
        images.append({"rootIndex": index, "path": str(output), "scale": scale, "padding": padding})
    return {"ok": True, "images": images}


def local_font_files(extra_folders):
    paths = set()
    windows_fonts = Path(os.environ["WINDIR"]) / "Fonts"
    user_fonts = Path(os.environ["LOCALAPPDATA"]) / "Microsoft/Windows/Fonts"
    for hive, folder in ((winreg.HKEY_LOCAL_MACHINE, windows_fonts), (winreg.HKEY_CURRENT_USER, user_fonts)):
        try:
            with winreg.OpenKey(hive, r"SOFTWARE\Microsoft\Windows NT\CurrentVersion\Fonts") as key:
                for index in range(winreg.QueryInfoKey(key)[1]):
                    value = winreg.EnumValue(key, index)[1]
                    if not isinstance(value, str):
                        continue
                    path = Path(os.path.expandvars(value))
                    if not path.is_absolute():
                        path = folder/path
                    if path.is_file():
                        paths.add(str(path))
        except OSError:
            pass
    for folder in [windows_fonts, user_fonts, *map(Path, extra_folders)]:
        if not folder.is_dir():
            continue
        for root, directories, files in os.walk(folder, followlinks=False):
            relative = Path(root).relative_to(folder)
            if len(relative.parts) >= 2:
                directories[:] = []
            for name in files:
                if Path(name).suffix.lower() in {".ttf", ".otf", ".ttc", ".otc"}:
                    paths.add(str(Path(root)/name))
    return sorted(paths)


def font_faces(path):
    if Path(path).suffix.lower() in {".ttc", ".otc"}:
        with TTCollection(path, lazy=True) as collection:
            return len(collection.fonts)
    return 1


def font_names(font):
    names = font["name"]
    postscript = names.getDebugName(6)
    if not postscript:
        return None
    result = {"name": postscript, "family": names.getDebugName(1) or postscript,
              "style": names.getDebugName(2) or ""}
    labels = []
    for name in names.names:
        if name.nameID in (1, 16):
            try:
                labels.append(name.toUnicode())
            except (UnicodeError, LookupError):
                pass
    result['labels'] = ' '.join(sorted(set(labels)))
    try:
        if 'OS/2' in font:
            metrics = font['OS/2']
            result['familyClass'] = metrics.sFamilyClass >> 8
            result['weight'] = metrics.usWeightClass
            result['panoseFamily'] = metrics.panose.bFamilyType
            result['serifStyle'] = metrics.panose.bSerifStyle
    except (KeyError, ValueError, AttributeError, IndexError, TTLibError, struct.error):
        pass  # Optional style metadata must not make a usable font fail.
    return result


def font_style(face):
    label = ' '.join(str(face.get(key, '')) for key in ('name', 'family', 'style', 'labels')).casefold()
    if any(word in label for word in ('圆体', '圓體', '圆黑', '圓黑', '圆简', '圓簡', '丸ゴ', 'round', 'yuanyuan', 'youyuan', 'marugo')):
        return 'rounded'
    if any(word in label for word in ('宋', '明体', '明體', '仿宋', 'serif', 'mincho', 'mingliu', 'simsun', 'fangsong')) and 'sans' not in label:
        return 'serif'
    if any(word in label for word in ('黑', '等线', '等線', 'sans', 'hei', 'gothic', 'arial', 'helvetica', 'dengxian')):
        return 'sans'
    if any(word in label for word in ('楷', '行书', '行書', '草书', '草書', '隶', '隸', '手写', '手寫', 'kaiti', 'lishu', 'script', 'handwriting', 'brush', 'cursive')):
        return 'script'
    family = face.get('familyClass', 0)
    if family in (1, 2, 3, 4, 5, 7):
        return 'serif'
    if family == 8:
        return 'sans'
    if family == 10 or face.get('panoseFamily') == 3:
        return 'script'
    if face.get('panoseFamily') == 2:
        serif = face.get('serifStyle', 0)
        if 2 <= serif <= 10:
            return 'serif'
        if 11 <= serif <= 15:
            return 'sans'
    return 'unknown'


def font_search_order(paths, keys, cache, priority_names, style_scores, style_report):
    entries = []
    for path in paths:
        key = keys.get(path)
        if key is None:
            continue
        faces = cache.get(key)
        if not isinstance(faces, list) or any(not isinstance(face, dict) or face.get('styleVersion') != 1 for face in faces):
            try:
                faces = []
                for number in range(font_faces(path)):
                    with TTFont(path, fontNumber=number, lazy=True) as font:
                        names = font_names(font)
                        if names:
                            faces.append({**names, 'face': number, 'styleVersion': 1})
                cache[key] = faces
            except (OSError, ValueError, KeyError, AttributeError, IndexError, TTLibError, struct.error, NotImplementedError):
                continue
        entries.extend((path, face, font_style(face)) for face in faces)
    visited = set()

    def unseen(entry, phase):
        identity = (entry[0], entry[1]['face'])
        if identity not in visited:
            visited.add(identity)
            return (*entry, phase, None)
        return None

    for entry in entries:
        if entry[1]['name'] in priority_names:
            request = unseen(entry, 'priority')
            if request:
                yield request
    standards = ('sourcehan', 'notosans', 'notoserif', 'msyh', 'simhei', 'simsun',
                 'gensen', 'youyuan', 'kaiti', 'arial', 'timesnewroman')
    for category in ('serif', 'sans', 'rounded', 'script'):
        reference_faces = [entry for entry in entries if entry[2] == category]
        reference_faces.sort(key=lambda entry: (
            next((n for n, word in enumerate(standards) if word in (entry[1]['name'] + entry[0]).casefold()), len(standards)),
            abs(entry[1].get('weight', 400) - 400), entry[1]['name']))
        families = set()
        chosen = 0
        for entry in reference_faces:
            family = entry[1]['family']
            if family in families:
                continue
            families.add(family)
            request = unseen(entry, 'probe')
            if request:
                yield request
                chosen += 1
            if chosen >= 6:
                break
    # Reuse the same catalog and probe scores. Search each group's preferred
    # categories in reading order, without letting another group's categories
    # or time spent searching exhaust its fallback.
    remaining = {}
    for entry in entries:
        if (entry[0], entry[1]['face']) not in visited:
            remaining.setdefault(entry[2], []).append(entry)
    for faces in remaining.values():
        faces.sort(key=lambda entry: abs(entry[1].get('weight', 400) - 400))
    style_report.extend([{'style': category, 'score': round(scores[category], 4)}
                         for category in sorted(scores, key=scores.get)] for scores in style_scores)
    for group_index, report in enumerate(style_report):
        ordered = [style['style'] for style in report]
        ordered.extend(category for category in ('serif', 'sans', 'rounded', 'script', 'unknown')
                       if category not in ordered)
        buckets = [remaining[category] for category in ordered if category in remaining]
        # A large category must leave time for other likely styles and fonts
        # with missing metadata. The highest ranked style leads each pass.
        for offset in range(0, max(map(len, buckets), default=0), 32):
            for faces in buckets:
                for entry in faces[offset:offset + 32]:
                    yield (*entry, 'category', group_index)


def character_ids(font):
    """Read cmap through FontTools without building every glyph's display name."""
    class IdNames:
        def getGlyphName(self, glyph_id):
            return glyph_id
        def getGlyphNameMany(self, glyph_ids):
            return glyph_ids
        def __getattr__(self, name):
            return getattr(font, name)
    table = newTable('cmap')
    table.decompile(font.reader['cmap'], IdNames())
    return table.getBestCmap()


class SelectedGlyfTable:
    def __init__(self, font):
        self.offsets = font['loca'].locations
        self.data = font.reader['glyf']
        self.glyphs = {}
    def getGlyphName(self, glyph_id):
        return str(glyph_id)
    def __getitem__(self, name):
        glyph_id = int(name)
        if glyph_id < 0 or glyph_id + 1 >= len(self.offsets):
            raise ValueError('Invalid glyph ID')
        if glyph_id not in self.glyphs:
            glyph = Glyph(self.data[self.offsets[glyph_id]:self.offsets[glyph_id + 1]])
            self.glyphs[glyph_id] = glyph
            glyph.expand(self)
        return self.glyphs[glyph_id]


class SelectedGlyphSet:
    """Use the same FontTools glyph decoder/pen, loading only requested IDs."""
    def __init__(self, font):
        self.table = SelectedGlyfTable(font)
        self.metrics = font.reader['hmtx']
        self.long_metrics = font['hhea'].numberOfHMetrics
        self.depth = 0
    def __contains__(self, name):
        try:
            return 0 <= int(name) < len(self.table.offsets) - 1
        except (ValueError, TypeError):
            return False
    def __getitem__(self, name):
        owner = self
        glyph_id = int(name)
        class Drawable:
            def draw(self, pen):
                if owner.depth >= 64:
                    raise ValueError('Glyph component nesting is too deep')
                glyph = owner.table[glyph_id]
                offset = 0
                if owner.depth == 0 and hasattr(glyph, 'xMin'):
                    position = glyph_id * 4 + 2 if glyph_id < owner.long_metrics else owner.long_metrics * 4 + (glyph_id - owner.long_metrics) * 2
                    offset = struct.unpack_from('>h', owner.metrics, position)[0] - glyph.xMin
                owner.depth += 1
                try:
                    glyph.draw(pen, owner.table, offset)
                finally:
                    owner.depth -= 1
        return Drawable()


class OutlinePen(BasePen):
    fractions = np.linspace(0, 1, 13)[1:]
    def __init__(self, glyphset):
        super().__init__(glyphset)
        self.contours = []
        self.current = []

    def _moveTo(self, point):
        self.current = [point]

    def _lineTo(self, point):
        self.current.append(point)

    def _curveToOne(self, b, c, d):
        a = self._getCurrentPoint()
        t = self.fractions
        u = 1-t
        self.current.extend(np.column_stack([u**3*a[k] + 3*u*u*t*b[k] + 3*u*t*t*c[k] + t**3*d[k] for k in (0, 1)]))

    def _qCurveToOne(self, b, c):
        a = self._getCurrentPoint()
        t = self.fractions
        self.current.extend(np.column_stack([(1-t)**2*a[k] + 2*(1-t)*t*b[k] + t*t*c[k] for k in (0, 1)]))

    def _closePath(self):
        if len(self.current) > 2:
            self.contours.append(np.asarray(self.current, dtype=np.float64))
        self.current = []

    def _endPath(self):
        self._closePath()


def font_glyph(font, glyphset, name, include_aspect=False):
    pen = OutlinePen(glyphset)
    glyphset[name].draw(pen)
    if not pen.contours:
        raise ValueError("字体字形为空。")
    points = np.concatenate(pen.contours)
    left, bottom = points.min(axis=0)
    right, top = points.max(axis=0)
    bounds = [left, top, right, bottom]
    scale = 96/max(1, top-bottom)
    mask = normalized(filled_contours(pen.contours, bounds, scale))
    fraction = (top-bottom)/font["head"].unitsPerEm
    return (mask, fraction, (right-left)/max(.001, top-bottom)) if include_aspect else (mask, fraction)


def candidate_score(source, candidate):
    intersection = np.minimum(source, candidate).sum()
    union = np.maximum(source, candidate).sum()
    return float(1-intersection/max(1, union))


def text_characters(text):
    return ''.join(char for char in text if not char.isspace())


def ink_bounds(glyphs):
    boxes = [glyph['bounds'] for glyph in glyphs]
    return [min(box[0] for box in boxes), max(box[1] for box in boxes),
            max(box[2] for box in boxes), min(box[3] for box in boxes)]


def assign_line_glyphs(glyphs, bounds, scale, lines, angle):
    assigned = [[] for _ in lines]
    missing = set()
    cosine, sine = math.cos(angle), math.sin(angle)
    for glyph in glyphs:
        box = glyph['bounds']
        left = (box[0] - bounds[0]) * scale + 16
        right = (box[2] - bounds[0]) * scale + 16
        middle = (left + right) / 2
        baseline = (bounds[1] - (box[1] + box[3]) / 2) * scale + 16
        x, y = middle * cosine + baseline * sine, -middle * sine + baseline * cosine
        half_width = (abs(cosine) * (right - left) + abs(sine) * (box[1] - box[3]) * scale) / 2
        candidates = []
        for index, line in enumerate(lines):
            height = max(1, line['height'])
            distance = abs(y - line['y'] - line['height'] / 2) / height
            if line['x'] - height * .2 <= x <= line['x'] + line['width'] + height * .2 and distance <= .75:
                overlap = max(0, min(x + half_width, line['x'] + line['width']) - max(x - half_width, line['x']))
                candidates.append((distance, -overlap / max(1, 2 * half_width), index))
        if not candidates:
            missing.add(id(glyph))
            continue
        # Low punctuation can fall inside both neighboring OCR boxes. Give it
        # one owner using the nearest row and actual horizontal ink overlap.
        assigned[min(candidates)[2]].append(glyph)
    return assigned, missing


def match_rows(snapshot, ocrs):
    rows = []
    roots = snapshot['roots']
    recognized = {item['rootIndex']: item['ocr'] for item in ocrs['results']}
    reading_order = sorted(range(len(roots)), key=lambda index: (-roots[index]['bounds'][1], roots[index]['bounds'][0]))
    for root_index in reading_order:
        root = roots[root_index]
        glyphs = glyphs_in(root)
        bounds = root["bounds"]
        scale = render_scale(root)
        ocr = recognized.get(root_index, {'lines': []})
        lines = [line for line in ocr['lines'] if text_characters(line['text'])]
        angle = math.radians(ocr.get('reading_angle_degrees', 0))
        assigned, missing = assign_line_glyphs(glyphs, bounds, scale, lines, angle)
        bands = geometry_bands(root)
        glyph_bands = {id(glyph): index for index, band in enumerate(bands) for glyph in band['glyphs']}
        segments = [(line, selected) for line, selected in zip(lines, assigned) if selected]
        for band in bands:
            run = []
            # Only make placeholders for uncovered ink. Existing OCR text
            # keeps its own span even if a neighboring word was not read.
            for glyph in [*sorted(band['glyphs'], key=lambda item: item['bounds'][0]), None]:
                if id(glyph) in missing:
                    run.append(glyph)
                elif run:
                    segments.append(({'text': '□' * len(run), 'score': 0, 'placeholder': True}, run))
                    run = []
        ordered = sorted(segments, key=lambda pair: (
            min(glyph_bands[id(glyph)] for glyph in pair[1]), min(glyph['bounds'][0] for glyph in pair[1])))
        for line, selected in ordered:
            selected.sort(key=lambda glyph: (glyph['bounds'][0] + glyph['bounds'][2]) * math.cos(angle)
                          - (glyph['bounds'][1] + glyph['bounds'][3]) * math.sin(angle))
            chars = list(text_characters(line['text']))
            placeholder = line.get('placeholder', False)
            rows.append({"rootIndex": root_index, "text": line["text"], "bounds": ink_bounds(selected),
                         "color": selected[0]["paths"][0]["color"], "glyphs": selected, "chars": chars,
                         "aligned": not placeholder and len(selected) == len(chars),
                         "needsReview": (line['score'] < .78 and not line.get('verifiedByLine')) or len(selected) != len(chars),
                         "placeholderCount": len(chars) if placeholder else 0})
    if not rows:
        raise ValueError("选区没有可用于还文的可见轮廓。")
    return rows


def geometry_bands(root):
    glyphs = glyphs_in(root)
    unit = float(np.median([g['bounds'][1] - g['bounds'][3] for g in glyphs]))
    bands = []
    for glyph in sorted(glyphs, key=lambda g: -(g['bounds'][1] + g['bounds'][3]) / 2):
        box = glyph['bounds']
        center, height = (box[1] + box[3]) / 2, box[1] - box[3]
        possible = [(abs(center - band['center']), band) for band in bands
                    if abs(center - band['center']) < .72 * max(unit, height, band['height'])]
        if possible:
            band = min(possible, key=lambda item: item[0])[1]
            band['glyphs'].append(glyph)
            band['centers'].append(center)
            band['center'] = float(np.median(band['centers']))
            band['height'] = max(band['height'], height)
        else:
            bands.append({'glyphs': [glyph], 'centers': [center], 'center': center, 'height': height})
    for band in bands:
        band['bounds'] = ink_bounds(band['glyphs'])
    return sorted(bands, key=lambda band: -band['bounds'][1])


def refine(snapshot, ocrs, folder):
    images = []
    for item_index, item in enumerate(ocrs['results']):
        root_index = item['rootIndex']
        root = snapshot['roots'][root_index]
        bounds, scale = root['bounds'], render_scale(root)
        lines = item['ocr']['lines']
        bands = geometry_bands(root)
        for band_index, band in enumerate(bands):
            box = band['bounds']
            center = (bounds[1] - (box[1] + box[3]) / 2) * scale + 16
            height = max(.01, box[1] - box[3]) * scale
            indices = [index for index, line in enumerate(lines)
                       if abs(line['y'] + line['height'] / 2 - center) < .72 * max(height, line['height'])]
            count = sum(len(text_characters(lines[index]['text'])) for index in indices)
            if count == len(band['glyphs']) and all(lines[index]['score'] >= .78 for index in indices):
                continue
            if len(images) >= 256:
                return {'ok': True, 'images': images}
            target = folder / ('refine-%d-%d' % (root_index, band_index))
            target.mkdir(exist_ok=True)
            context = bands[max(0, band_index - 1):min(len(bands), band_index + 2)]
            context_glyphs = [glyph for nearby in context for glyph in nearby['glyphs']]
            context_bounds = [min(nearby['bounds'][0] for nearby in context), max(nearby['bounds'][1] for nearby in context),
                              max(nearby['bounds'][2] for nearby in context), min(nearby['bounds'][3] for nearby in context)]
            # Keep neighboring lines as detection context. Isolated hairline
            # rows can be harder for the same OCR model than a small paragraph.
            cropped = prepare({'roots': [{'bounds': context_bounds, 'children': context_glyphs, 'samplingHeight': 64}]}, target)['images'][0]
            request = {'rootIndex': root_index, 'itemIndex': item_index, 'bandIndex': band_index,
                       'lineIndices': indices, 'bounds': box, 'cropBounds': context_bounds,
                       'scale': cropped['scale'], 'expectedCount': len(band['glyphs']), 'path': cropped['path']}
            band_glyphs = sorted(band['glyphs'], key=lambda glyph: glyph['bounds'][0])
            gaps = [right['bounds'][0] - left['bounds'][2] for left, right in zip(band_glyphs, band_glyphs[1:])]
            # Keep distant columns separate. Opposite glyph sizes, for example
            # a small plus sign beside two words, still share one reading line.
            if (1 < len(band_glyphs) <= 128 and abs(item['ocr'].get('reading_angle_degrees', 0)) <= 6
                    and box[2] - box[0] >= box[1] - box[3] and max(gaps) <= 2.5 * band['height']):
                if len(context) == 1:
                    request['linePath'] = cropped['path']
                else:
                    line_folder = target / 'line'
                    line_folder.mkdir(exist_ok=True)
                    line = {'bounds': box, 'children': band_glyphs, 'samplingHeight': 80}
                    request['linePath'] = prepare({'roots': [line]}, line_folder)['images'][0]['path']
            images.append(request)
    return {'ok': True, 'images': images}


def apply_refinement(snapshot, original, refinements):
    results = json.loads(json.dumps(original['results']))
    removed = {index: set() for index in range(len(results))}
    additions = {index: [] for index in range(len(results))}
    corrected = 0
    for repair in refinements['repairs']:
        request = repair['request']
        item_index = request['itemIndex']
        target_bounds = request['bounds']
        old_lines = sorted((results[item_index]['ocr']['lines'][index] for index in request['lineIndices']),
                           key=lambda line: line['x'])
        old_count = sum(len(text_characters(line['text'])) for line in old_lines)
        expected = request['expectedCount']
        direct = repair.get('lineOcr')
        if direct:
            text = direct['text']
            chars = text_characters(text)
            if direct['score'] < .78 or len(chars) != expected:
                continue
            if old_count == expected and ''.join(text_characters(line['text']) for line in old_lines) == chars:
                # Keep the original boxes. This protects the spaces around a
                # separately detected symbol, and later allows separate fonts.
                for line in old_lines:
                    line['verifiedByLine'] = True
                corrected += 1
                continue
            # A new line reading must agree with already legible parts in
            # order. Equal glyph counts alone do not verify the transcript.
            cursor = 0
            for line in old_lines:
                if line['score'] >= .78:
                    part = text_characters(line['text'])
                    position = chars.find(part, cursor)
                    if position < 0:
                        break
                    cursor = position + len(part)
            else:
                predicted = [direct]
                cursor = None
            if cursor is not None:
                continue
        else:
            recognized = repair['ocr']
            target_center = (target_bounds[1] + target_bounds[3]) / 2
            target_height = target_bounds[1] - target_bounds[3]
            predicted = [line for line in recognized['lines'] if line['text'] and
                         abs(request['cropBounds'][1] - (line['y'] + line['height'] / 2 - 16) / request['scale'] - target_center)
                         < .72 * max(target_height, line['height'] / request['scale'])]
            predicted.sort(key=lambda line: line['x'])
            text = ''
            for line in predicted:
                if text and text[-1].isascii() and text[-1].isalnum() and line['text'][0].isascii() and line['text'][0].isalnum():
                    text += ' '
                text += line['text']
        if not predicted:
            continue
        score = min(line['score'] for line in predicted)
        quality = (abs(len(text_characters(text)) - expected), -score)
        old_quality = (abs(old_count - expected), -min((line['score'] for line in old_lines), default=0))
        if quality > old_quality or score <= 0:
            continue
        box = request['bounds']
        root = snapshot['roots'][request['rootIndex']]
        bounds, scale = root['bounds'], render_scale(root)
        additions[item_index].append({'text': text, 'score': score,
            'x': (box[0] - bounds[0]) * scale + 16, 'y': (bounds[1] - box[1]) * scale + 16,
            'width': (box[2] - box[0]) * scale, 'height': (box[1] - box[3]) * scale})
        removed[item_index].update(request['lineIndices'])
        corrected += 1
    for index, result in enumerate(results):
        result['ocr']['lines'] = [line for line_index, line in enumerate(result['ocr']['lines']) if line_index not in removed[index]] + additions[index]
        result['ocr']['lines'].sort(key=lambda line: (line['y'], line['x']))
    return {'ok': True, 'results': results, 'regionsRetried': corrected}


def match_fonts(snapshot, rows, cache_folder, require_reliable=True):
    # Several distinctive characters are more reliable than matching one I/1.
    samples = []
    for row in rows:
        row_samples = []
        unique = set()
        for index, char in enumerate(row["chars"]):
            if char in unique:
                continue
            unique.add(char)
            row_samples.append((index, char, glyph_mask(row["glyphs"][index])))
            if len(unique) >= 4:
                break
        samples.append(row_samples)
    cache_path = cache_folder/"font-faces-v1.json"
    try:
        cache = read_json(cache_path)
    except (OSError, ValueError):
        cache = {}
    if not isinstance(cache, dict):
        cache = {}
    paths = local_font_files(snapshot["fontDirectories"])
    preferred = set(snapshot["preferredFonts"])
    recent_path = cache_folder / 'recent-matches-v1.json'
    try:
        recent = read_json(recent_path)
        recent = [name for name in recent if isinstance(name, str)][:8] if isinstance(recent, list) else []
    except (OSError, ValueError):
        recent = []
    priority_names = set(list(snapshot['preferredFonts'])[:8] + recent[:4])
    common = ["msyh", "simsun", "arial", "simhei", "stsong", "adobesong", "SourceHanSans", "NotoSans", "SourceHanSerif", "NotoSerif"]
    def priority(path):
        name = Path(path).name.lower()
        return next((i for i, word in enumerate(common) if word.lower() in name), len(common)), path
    paths.sort(key=priority)
    keys = {}
    for path in paths:
        try:
            info = Path(path).stat()
            key = hashlib.sha256(f'{path}|{info.st_size}|{info.st_mtime_ns}'.encode()).hexdigest()
            keys[path] = key
        except OSError:
            pass
    signature = hashlib.sha256(json.dumps(sorted(keys.items()), separators=(',', ':')).encode())
    signature.update(b'ordered-font-groups-v4')
    signature.update(str(require_reliable).encode())
    for row, row_samples in zip(rows, samples):
        signature.update(struct.pack('<I', len(row_samples)))
        for index, char, mask in row_samples:
            signature.update(char.encode('utf-8'))
            signature.update(np.rint(mask * 255).astype(np.uint8).tobytes())
            left, top, right, bottom = row['glyphs'][index]['bounds']
            signature.update(struct.pack('<dd', top - bottom, right - left))
    match_key = signature.hexdigest()
    matches_path = cache_folder / 'group-font-matches-v1.json'
    try:
        matches = read_json(matches_path) if matches_path.stat().st_size <= 2 * 1024 * 1024 else {}
        if not isinstance(matches, dict) or len(matches) > 128:
            matches = {}
        remembered = matches.get(match_key)
        if remembered and len(remembered['rows']) == len(rows) and len(remembered['fontSources']) == len(rows):
            restored_rows = []
            for row, remembered_row in zip(rows, remembered['rows']):
                restored_rows.append({**remembered_row, **{key: row[key] for key in ('rootIndex', 'text', 'bounds', 'color')}})
            return {**remembered, 'rows': restored_rows, 'elapsed': 0.0, 'fontsCompared': 0,
                    'fontsLoaded': 0, 'glyphsRendered': 0, 'cachedFaces': len(rows), 'facesScanned': 0}
    except (OSError, ValueError, KeyError, TypeError):
        matches = {}
    ranked = [[] for row in rows]
    def reliable_match(candidates):
        if not candidates:
            return False
        best = candidates[0]
        return best["maximum"] < (0.065 if len(best["sizes"]) >= 2 else 0.02)
    def strict_match(candidates):
        if not candidates:
            return False
        best = candidates[0]
        if len(best['sizes']) >= 3 and best['score'] < .03 and best['maximum'] < .05:
            return True
        return best['maximum'] < (0.035 if len(best['sizes']) >= 2 else .02)
    started = time.monotonic()
    checked = 0
    loaded = 0
    rendered = 0
    features_cache = FontFeatureCache(cache_folder)
    font_sources = {}
    row_chars = [set(map(ord, row['chars'])) for row in rows]
    style_scores = [{} for row in rows]
    style_report = []
    group_search_start = {}
    seconds_per_group = max(.10, (25 if require_reliable else 10) / len(rows))
    compared_faces = 0
    for path, face, category, phase, group_index in font_search_order(paths, keys, cache, priority_names, style_scores, style_report):
        if group_index is None:
            pending = [index for index, candidates in enumerate(ranked)
                       if samples[index] and not strict_match(candidates)]
            if not pending:
                break
        else:
            now = time.monotonic()
            if (not samples[group_index] or reliable_match(ranked[group_index]) or
                    now - group_search_start.setdefault(group_index, now) > seconds_per_group):
                continue
            pending = [group_index]
        try:
            key = keys[path]
            font_sources.setdefault(face['name'], {'path': path, 'face': face['face'],
                'key': key + ':' + str(face['face']) + ':poly12-72x96-v2'})
            compared_faces += 1
            face_key = key + ':' + str(face['face']) + ':poly12-72x96-v2'
            features = features_cache.get(face_key)
            dirty = features is None
            with contextlib.ExitStack() as stack:
                font = None
                cmap = None
                glyphset = None
                if features is None:
                    font = stack.enter_context(TTFont(path, fontNumber=face['face'], lazy=True))
                    loaded += 1
                    if 'fvar' in font:
                        cmap = None
                    else:
                        try:
                            cmap = character_ids(font)
                        except (KeyError, ValueError, TTLibError, AttributeError):
                            cmap = font.getBestCmap()
                    coverage = np.zeros(FontFeatureCache.coverage_bytes, dtype=np.uint8)
                    if cmap:
                        codes = np.fromiter(cmap, dtype=np.uint32)
                        codes = codes[codes < 0x110000]
                        np.bitwise_or.at(coverage, codes >> 3, (1 << (codes & 7)).astype(np.uint8))
                    features = {'usable': bool(cmap), 'coverage': coverage.tobytes(), 'glyphs': {}}
                if not features['usable']:
                    if dirty:
                        features_cache.put(face_key, features)
                    continue
                coverage = features['coverage']
                eligible = [index for index in pending
                            if all(coverage[code >> 3] & (1 << (code & 7)) for code in row_chars[index])]
                memo = {}
                for row_index in eligible:
                    row = rows[row_index]
                    scores, sizes = [], []
                    for index, char, source in samples[row_index]:
                        if char not in memo:
                            packed = features['glyphs'].get(char)
                            try:
                                raw = base64.b64decode(packed[0], validate=True)
                                fraction = float(packed[1])
                                aspect = float(packed[2])
                                if len(raw) != 72 * 96 or not math.isfinite(fraction) or fraction <= 0 or not math.isfinite(aspect) or aspect <= 0:
                                    raise ValueError('Invalid cached glyph metrics')
                                candidate = np.frombuffer(raw, dtype=np.uint8).reshape((96, 72)).astype(np.float32) / 255
                            except (ValueError, TypeError, IndexError, KeyError):
                                if font is None:
                                    font = stack.enter_context(TTFont(path, fontNumber=face['face'], lazy=True))
                                    loaded += 1
                                try:
                                    if glyphset is None:
                                        if 'glyf' in font:
                                            cmap = character_ids(font)
                                            glyphset = SelectedGlyphSet(font)
                                        else:
                                            cmap = font.getBestCmap()
                                            glyphset = font.getGlyphSet()
                                    candidate, fraction, aspect = font_glyph(font, glyphset, cmap[ord(char)], include_aspect=True)
                                except (KeyError, ValueError, TTLibError, AttributeError, IndexError, struct.error):
                                    # Unsupported formats keep the original FontTools path.
                                    cmap = font.getBestCmap()
                                    glyphset = font.getGlyphSet()
                                    candidate, fraction, aspect = font_glyph(font, glyphset, cmap[ord(char)], include_aspect=True)
                                rendered += 1
                                features['glyphs'][char] = [base64.b64encode(np.rint(candidate * 255).astype(np.uint8).tobytes()).decode('ascii'), fraction, aspect]
                                dirty = True
                            memo[char] = candidate, fraction, aspect
                        candidate, fraction, aspect = memo[char]
                        left, top, right, bottom = row['glyphs'][index]['bounds']
                        width_ratio = max(.001, right - left) / max(.001, top - bottom) / max(.001, aspect)
                        width_penalty = min(.18, .22 * abs(math.log(width_ratio)))
                        scores.append(candidate_score(source, candidate) + width_penalty)
                        sizes.append((top - bottom) / fraction)
                    # The root's majority style wins. One minority font or
                    # uncertain OCR sample must not spoil a whole-group fit.
                    majority_scores = sorted(scores)[:-1] if len(scores) >= 3 else scores
                    score = float(np.mean(majority_scores))
                    previous = next((entry for entry in ranked[row_index] if entry["font"] == face["name"]), None)
                    if previous and previous["score"] <= score:
                        continue
                    ranked[row_index] = [entry for entry in ranked[row_index] if entry["font"] != face["name"]]
                    ranked[row_index].append({"font": face["name"], "score": score,
                                              "maximum": max(majority_scores), "sizes": sizes})
                    ranked[row_index].sort(key=lambda item: item["score"])
                    ranked[row_index] = ranked[row_index][:5]
                    checked += 1
                    if phase in ("priority", "probe"):
                        style_scores[row_index][category] = min(style_scores[row_index].get(category, 1.0), score)
                if dirty:
                    features_cache.put(face_key, features)
                if all(not row_samples or (strict_match if phase in ("priority", "probe") else reliable_match)(best)
                       for best, row_samples in zip(ranked, samples)):
                    break
        except (OSError, ValueError, KeyError, AttributeError, IndexError, struct.error, NotImplementedError, TTLibError, AssertionError):
            continue
    features_cache.close()
    try:
        cache_folder.mkdir(parents=True, exist_ok=True)
        write_json(cache_path, cache)
    except OSError:
        pass  # Derived cache is optional, including on restricted profiles.
    output = []
    for row, candidates in zip(rows, ranked):
        height = row['bounds'][1] - row['bounds'][3]
        size = float(np.median(candidates[0]['sizes'])) if candidates else height / .72
        output.append({key: row[key] for key in ("rootIndex", "text", "bounds", "color")})
        output[-1].update({"font": candidates[0]["font"] if candidates else "", "fonts": [face["font"] for face in candidates],
                           "size": size, "tracking": 0})
    result = {"ok": True, "rows": output, "fontCandidates": [[{k: v for k, v in item.items() if k not in {"sizes", "maximum"}} for item in candidates] for candidates in ranked],
            "fontsCompared": checked, "elapsed": round(time.monotonic()-started, 2),
            "fontStyles": style_report, "facesScanned": compared_faces,
            "fontsLoaded": loaded, "glyphsRendered": rendered, "cachedFaces": features_cache.hits,
            "fontSources": [font_sources[candidates[0]['font']] if candidates else None for candidates in ranked],
            "maximumScores": [candidates[0]['maximum'] if candidates else 1.0 for candidates in ranked]}
    try:
        if all(reliable_match(candidates) for candidates in ranked):
            matches.pop(match_key, None)
            matches[match_key] = {**result, 'rows': [{key: value for key, value in row.items()
                                                   if key not in ('rootIndex', 'text', 'bounds', 'color')} for row in output]}
            while len(matches) > 128:
                del matches[next(iter(matches))]
            write_json(matches_path, matches)
    except (OSError, ValueError):
        pass
    return result


def row_weight(row):
    if '_inkWeight' in row:
        return row['_inkWeight']
    values = []
    for index, char in enumerate(row['chars']):
        if not char.isalnum():
            continue
        mask = glyph_mask(row['glyphs'][index])
        distance = cv2.distanceTransform((mask > .5).astype(np.uint8), cv2.DIST_L2, 3)
        ridge = distance[(distance >= cv2.dilate(distance, np.ones((3, 3), dtype=np.uint8)) - .01) & (distance > 0)]
        if len(ridge):
            values.append(float(np.median(ridge)))
        if len(values) >= 2:
            break
    row['_inkWeight'] = float(np.median(values)) if values else 1.0
    return row['_inkWeight']


def row_script(row):
    cjk = sum(char.isalpha() and ord(char) >= 0x2e80 for char in row['chars'])
    latin = sum(char.isalpha() and char.isascii() for char in row['chars'])
    return 'cjk' if cjk > latin else 'latin'


def split_mixed_line(row):
    if not row['aligned']:
        return [row]
    positions = [index for index, char in enumerate(row['text']) if not char.isspace()]
    scripts = [(index, 'latin' if char.isascii() else 'cjk')
               for index, char in enumerate(row['chars']) if char.isalpha() and (char.isascii() or ord(char) >= 0x2e80)]
    boundaries = [0]
    if {script for _, script in scripts} == {'latin', 'cjk'}:
        previous = scripts[0][1]
        for index, script in scripts[1:]:
            if script != previous:
                boundaries.append(index)
                previous = script
    colors = [glyph['paths'][0]['color'] for glyph in row['glyphs']]
    boundaries.extend(index for index in range(1, len(colors)) if colors[index] != colors[index - 1])
    if len(boundaries) == 1:
        return [row]
    boundaries.append(len(positions))
    boundaries = sorted(set(boundaries))
    output = []
    for start, end in zip(boundaries, boundaries[1:]):
        glyphs = row['glyphs'][start:end]
        output.append({**row, 'text': row['text'][positions[start]:positions[end-1]+1],
                       'glyphs': glyphs, 'bounds': ink_bounds(glyphs), 'chars': row['chars'][start:end],
                       'color': colors[start]})
    return output


def representative_group(rows):
    aligned = [row for row in rows if row['aligned']]
    if not aligned:
        return {**rows[0], 'chars': []}
    scripts = {}
    for row in aligned:
        script = row_script(row)
        scripts[script] = scripts.get(script, 0) + len(row['chars'])
    main_script = max(scripts, key=scripts.get)
    main_rows = [row for row in aligned if row_script(row) == main_script]
    median_weight = float(np.median([row_weight(row) for row in main_rows]))
    ordered = sorted(main_rows, key=lambda row: abs(math.log(max(.01, row_weight(row)) / max(.01, median_weight))))
    pairs, seen = [], set()
    # Sample across the group, instead of doing a full font search for every row.
    ordered += aligned
    for row in ordered:
        for index, char in enumerate(row['chars']):
            if char in seen or not char.isalnum():
                continue
            seen.add(char)
            pairs.append((char, row['glyphs'][index]))
            break
        if len(pairs) >= 4:
            break
    if len(pairs) < 4:
        for row in aligned:
            for index, char in enumerate(row['chars']):
                if char not in seen:
                    seen.add(char)
                    pairs.append((char, row['glyphs'][index]))
                if len(pairs) >= 4:
                    break
            if len(pairs) >= 4:
                break
    first = rows[0]
    group = {key: first[key] for key in ('rootIndex', 'bounds', 'color')}
    group.update(text=''.join(pair[0] for pair in pairs), chars=[pair[0] for pair in pairs],
                 glyphs=[pair[1] for pair in pairs])
    return group


class GroupFontReader:
    def __init__(self, source, feature_cache, stack):
        self.source, self.cache, self.stack = source, feature_cache, stack
        self.features = self.cache.get(source['key'])
        self.font = self.cmap = self.glyphset = None
        self.memo = {}
        self.dirty = False

    def get(self, char):
        if char in self.memo:
            return self.memo[char]
        packed = self.features['glyphs'].get(char) if self.features else None
        if packed:
            try:
                raw, fraction = base64.b64decode(packed[0], validate=True), float(packed[1])
                if len(raw) == 72 * 96 and math.isfinite(fraction) and fraction > 0:
                    result = np.frombuffer(raw, dtype=np.uint8).reshape((96, 72)).astype(np.float32) / 255, fraction
                    self.memo[char] = result
                    return result
            except (ValueError, TypeError, IndexError):
                pass
        if self.font is None:
            self.font = self.stack.enter_context(TTFont(self.source['path'], fontNumber=self.source['face'], lazy=True))
            self.cmap = character_ids(self.font) if 'glyf' in self.font else self.font.getBestCmap()
            self.glyphset = SelectedGlyphSet(self.font) if 'glyf' in self.font else self.font.getGlyphSet()
        if ord(char) not in self.cmap:
            raise KeyError(char)
        try:
            result = font_glyph(self.font, self.glyphset, self.cmap[ord(char)])
        except (KeyError, ValueError, TTLibError, AttributeError, IndexError, struct.error):
            self.cmap = self.font.getBestCmap()
            self.glyphset = self.font.getGlyphSet()
            result = font_glyph(self.font, self.glyphset, self.cmap[ord(char)])
        self.memo[char] = result
        if self.features:
            self.features['glyphs'][char] = [base64.b64encode(np.rint(result[0] * 255).astype(np.uint8).tobytes()).decode('ascii'), result[1]]
            self.dirty = True
        return result

    def save(self):
        if self.dirty:
            self.cache.put(self.source['key'], self.features)


def match(snapshot, ocrs, cache_folder):
    started = time.monotonic()
    source_rows = match_rows(snapshot, ocrs)
    rows = [fragment for index, row in enumerate(source_rows)
            for fragment in split_mixed_line({**row, 'sourceLine': index})]
    scripts_by_root = {}
    for row in rows:
        if any(char.isalpha() for char in row['chars']):
            scripts_by_root.setdefault(row['rootIndex'], row_script(row))
    groups = {}
    for index, row in enumerate(rows):
        row['index'] = index
        script = row_script(row) if any(char.isalpha() for char in row['chars']) else scripts_by_root.get(row['rootIndex'], 'latin')
        key = (row['rootIndex'], json.dumps(row['color'], sort_keys=True), script)
        groups.setdefault(key, []).append(row)
    batches = list(groups.values())
    representatives = [representative_group(batch) for batch in batches]
    primary = match_fonts(snapshot, representatives, cache_folder)
    resolved, different, primary_choices = {}, {}, {}
    feature_cache = FontFeatureCache(cache_folder)
    style_samples = 0
    try:
        with contextlib.ExitStack() as stack:
            for group_index, batch in enumerate(batches):
                font = primary['rows'][group_index]
                source = primary['fontSources'][group_index]
                reader = GroupFontReader(source, feature_cache, stack) if source else None
                for row in batch:
                    primary_choices[row['index']] = (font, representatives[group_index])
                    changed = False
                    if row['aligned'] and reader:
                        unique = set()
                        compared_scores = []
                        for index, char in enumerate(row['chars']):
                            if not char.isalnum() or char in unique:
                                continue
                            unique.add(char)
                            style_samples += 1
                            try:
                                candidate, _ = reader.get(char)
                                score = candidate_score(glyph_mask(row['glyphs'][index]), candidate)
                                compared_scores.append(score)
                            except (OSError, KeyError, ValueError, TTLibError, AttributeError, IndexError, struct.error):
                                changed = True
                                break
                            if len(unique) >= 2:
                                break
                        if compared_scores and max(compared_scores) > max(.18, primary['maximumScores'][group_index] + .08):
                            changed = True
                    if changed:
                        weight_group = round(math.log(max(.01, row_weight(row))) / math.log(1.35))
                        key = (group_index, weight_group)
                        different.setdefault(key, []).append(row)
                    else:
                        resolved[row['index']] = (font, representatives[group_index])
                if reader:
                    reader.save()
    finally:
        feature_cache.close()
    secondary = None
    accepted_secondary = []
    if different:
        secondary_batches = list(different.values())
        secondary_reps = [representative_group(batch) for batch in secondary_batches]
        secondary = match_fonts(snapshot, secondary_reps, cache_folder, require_reliable=False)
        for group_index, batch in enumerate(secondary_batches):
            candidates = secondary['fontCandidates'][group_index]
            best_score = candidates[0]['score'] if candidates else 1.0
            previous_font = primary_choices[batch[0]['index']][0]['font']
            previous_score = next((candidate['score'] for candidate in candidates if candidate['font'] == previous_font), .65)
            proven = best_score < .12 and best_score + .04 < previous_score
            if proven:
                accepted_secondary.append(candidates)
            for row in batch:
                resolved[row['index']] = (secondary['rows'][group_index], secondary_reps[group_index]) if proven else primary_choices[row['index']]
    output_by_line = [[] for _ in source_rows]
    for row in rows:
        font, representative = resolved[row['index']]
        source_height = float(np.median([glyph['bounds'][1] - glyph['bounds'][3] for glyph in representative['glyphs']]))
        row_height = float(np.median([glyph['bounds'][1] - glyph['bounds'][3] for glyph in row['glyphs']]))
        result = {key: row[key] for key in ('rootIndex', 'text', 'bounds', 'color')}
        size = min(1296, max(.1, font['size'] * row_height / max(.001, source_height)))
        result.update(font=font['font'], fonts=font['fonts'], size=size, tracking=0)
        output_by_line[row['sourceLine']].append(result)
    output = []
    for original, fragments in zip(source_rows, output_by_line):
        if (len(fragments) > 1 and len({part['font'] for part in fragments}) == 1
                and all(part['color'] == fragments[0]['color'] for part in fragments)):
            # Matching both scripts can still resolve to the same typeface.
            # Keep the original transcript as one editable line in that case.
            common_fonts = [name for name in fragments[0]['fonts'] if all(name in part['fonts'] for part in fragments)]
            output.append({**fragments[0], 'text': original['text'], 'bounds': original['bounds'], 'fonts': common_fonts})
        else:
            output.extend(fragments)
    metrics = [primary] + ([secondary] if secondary else [])
    return {'ok': True, 'rows': output,
            'fontCandidates': primary['fontCandidates'] + accepted_secondary,
            'fontsCompared': sum(metric['fontsCompared'] for metric in metrics),
            'fontsLoaded': sum(metric['fontsLoaded'] for metric in metrics),
            'glyphsRendered': sum(metric['glyphsRendered'] for metric in metrics),
            'cachedFaces': sum(metric['cachedFaces'] for metric in metrics),
            'fontGroups': len(batches) + len(accepted_secondary), 'styleSamples': style_samples,
            'fontStyles': primary['fontStyles'], 'facesScanned': sum(metric['facesScanned'] for metric in metrics),
            'reviewRows': sum(row['needsReview'] for row in source_rows),
            'placeholderCount': sum(row['placeholderCount'] for row in source_rows),
            'defaultFontRows': sum(not row['font'] for row in output),
            'elapsed': round(time.monotonic() - started, 2)}


def run_command(snapshot, snapshot_path, command, ocr_path=None, auxiliary_path=None):
    if command == 'reload':
        snapshot.clear()
        snapshot.update(read_json(snapshot_path))
        command = 'prepare'
    if command == 'prepare':
        if snapshot.get('vectorPath'):
            try:
                from vector_input import load_export
                snapshot['roots'] = load_export(snapshot, snapshot_path)
                snapshot['vectorPath'] = None
            except Exception as error:
                logging.getLogger(__name__).info('Vector reader fallback: %s', error)
                return {'ok': True, 'legacyRequired': True}
        return prepare(snapshot, snapshot_path.parent)
    if command == 'match':
        return match(snapshot, read_json(ocr_path), Path(auxiliary_path))
    if command == 'refine':
        return refine(snapshot, read_json(ocr_path), Path(auxiliary_path))
    if command == 'applyRefinement':
        return apply_refinement(snapshot, read_json(ocr_path), read_json(auxiliary_path))
    raise ValueError('未知还文操作。')


def run_request(snapshot, snapshot_path, request):
    try:
        with contextlib.redirect_stdout(sys.stderr):
            result = run_command(snapshot, snapshot_path, request['command'],
                                 request.get('ocr'), request.get('auxiliary'))
    except Exception as error:
        result = {'ok': False, 'message': str(error)}
    print(json.dumps(result, ensure_ascii=True), flush=True)


def main():
    try:
        command, snapshot_path = sys.argv[1:3]
        snapshot_path = Path(snapshot_path)
        snapshot = read_json(snapshot_path)
        if command == '--serve':
            # The parent owns one worker for one selection. Reading the snapshot
            # once also keeps all phases bound to the same captured geometry.
            for line in sys.stdin:
                run_request(snapshot, snapshot_path, json.loads(line))
        else:
            args = (sys.argv[3:] + [None, None])[:2]
            run_request(snapshot, snapshot_path, {'command': command, 'ocr': args[0], 'auxiliary': args[1]})
    except Exception as error:
        print(json.dumps({'ok': False, 'message': str(error)}, ensure_ascii=True), flush=True)


if __name__ == "__main__":
    main()
