"""Read the selected, plain filled paths exported by Illustrator itself."""
import copy
import math
from pathlib import Path
import sys

sys.path.insert(0, str(Path(__file__).with_name('pypdf.whl')))
from pypdf import PdfReader


def glyphs(node):
    if node.get('paths'):
        yield node
    else:
        for child in node['children']:
            yield from glyphs(child)


def compose(left, right):
    a, b, c, d, e, f = left
    g, h, i, j, k, l = right
    return (a*g+c*h, b*g+d*h, a*i+c*j, b*i+d*j, a*k+c*l+e, b*k+d*l+f)


def map_point(matrix, x, y):
    a, b, c, d, e, f = matrix
    return [a*x+c*y+e, b*x+d*y+f]


def path_bounds(paths):
    values = [[], []]
    for path in paths:
        points = path['points']
        for index, point in enumerate(points):
            following = points[(index+1) % len(points)]
            for axis in (0, 1):
                a, b, c, d = point[0][axis], point[2][axis], following[1][axis], following[0][axis]
                values[axis].append(a)
                quadratic = -a+3*b-3*c+d
                linear = 2*(a-2*b+c)
                constant = b-a
                if abs(quadratic) < 1e-12:
                    roots = [-constant/linear] if abs(linear) > 1e-12 else []
                else:
                    determinant = linear*linear-4*quadratic*constant
                    roots = [(-linear+s*math.sqrt(determinant))/(2*quadratic) for s in (-1, 1)] if determinant >= 0 else []
                for t in roots:
                    if 0 < t < 1:
                        u = 1-t
                        values[axis].append(u*u*u*a+3*u*u*t*b+3*u*t*t*c+t*t*t*d)
    if not all(values):
        raise ValueError('Empty vector path')
    return [min(values[0]), max(values[1]), max(values[0]), min(values[1])]


def read_painted_paths(page):
    content = page.get_contents()
    if content is None or len(content.get_data()) > 32*1024*1024:
        raise ValueError('Vector content size is unsupported')
    matrix = (1, 0, 0, 1, 0, 0)
    stack, contours, current, painted = [], [], None, []
    points = 0
    allowed = {b'k', b'g', b'rg', b'cs', b'sc', b'scn', b'ri', b'BDC', b'BMC', b'EMC', b'w', b'M', b'J', b'j', b'd', b'i'}

    def close_path():
        if current and len(current) > 1 and math.dist(current[-1][0], current[0][0]) < 1e-8:
            current[0][1] = current[-1][1]
            current.pop()

    for operands, operator in content.operations:
        if operator == b'q':
            stack.append(matrix)
        elif operator == b'Q':
            if not stack:
                raise ValueError('Unbalanced vector graphics state')
            matrix = stack.pop()
        elif operator == b'cm':
            matrix = compose(matrix, tuple(map(float, operands)))
        elif operator == b'gs':
            state = page['/Resources']['/ExtGState'][operands[0]]
            if (float(state.get('/ca', 1)) != 1 or state.get('/BM', '/Normal') != '/Normal'
                    or state.get('/SMask', '/None') != '/None'):
                raise ValueError('Transparency requires the established path reader')
        elif operator == b'm':
            point = map_point(matrix, *map(float, operands))
            current = [[point, point, point]]
            contours.append(current)
        elif operator == b're':
            x, y, width, height = map(float, operands)
            current = []
            for px, py in ((x,y), (x+width,y), (x+width,y+height), (x,y+height)):
                point = map_point(matrix, px, py)
                current.append([point, point, point])
            contours.append(current)
        elif operator in (b'l', b'c', b'v', b'y'):
            if current is None:
                raise ValueError('Vector segment without a start')
            args = list(map(float, operands))
            if operator == b'l':
                point = map_point(matrix, *args)
                current.append([point, point, point])
            else:
                if operator == b'c':
                    first, second, point = [map_point(matrix, *args[i:i+2]) for i in (0,2,4)]
                elif operator == b'v':
                    first = current[-1][0]
                    second, point = map_point(matrix, *args[:2]), map_point(matrix, *args[2:])
                else:
                    first = map_point(matrix, *args[:2])
                    second = point = map_point(matrix, *args[2:])
                current[-1][2] = first
                current.append([point, second, point])
        elif operator == b'h':
            close_path()
        elif operator in (b'f', b'f*'):
            close_path()
            paths = [{'points': c, 'evenodd': operator == b'f*'} for c in contours if len(c) > 1]
            points += sum(len(path['points']) for path in paths)
            if not paths or points > 120000:
                raise ValueError('Unsupported vector path count')
            painted.append({'paths': paths, 'bounds': path_bounds(paths)})
            contours, current = [], None
        elif operator in (b'W', b'W*'):
            # Illustrator wraps the whole export in one page-sized clip.
            if painted or stack and len(stack) != 1 or len(contours) != 1 or len(contours[0]) != 4:
                raise ValueError('Artwork clipping requires the established path reader')
            clip = path_bounds([{'points': contours[0]}])
            page_box = [float(page.cropbox.left), float(page.cropbox.top), float(page.cropbox.right), float(page.cropbox.bottom)]
            if max(abs(a-b) for a,b in zip(clip,page_box)) > .005:
                raise ValueError('Unexpected vector clip')
        elif operator == b'n':
            contours, current = [], None
        elif operator not in allowed:
            raise ValueError('Unsupported vector operator '+repr(operator))
    if stack or contours:
        raise ValueError('Incomplete vector path content')
    return painted


def load_export(snapshot, snapshot_path):
    exported = Path(snapshot['vectorPath']).resolve(strict=True)
    if exported.parent != Path(snapshot_path).resolve(strict=True).parent or exported.stat().st_size > 48*1024*1024:
        raise ValueError('Unexpected vector export path')
    reader = PdfReader(exported, strict=True)
    if reader.is_encrypted or len(reader.pages) != 1:
        raise ValueError('Unsupported vector export document')
    page = reader.pages[0]
    roots = copy.deepcopy(snapshot['roots'])
    leaves = [leaf for root in roots for leaf in glyphs(root)]
    left = min(root['bounds'][0] for root in roots)-float(page.cropbox.left)
    bottom = min(root['bounds'][3] for root in roots)-float(page.cropbox.bottom)
    painted = read_painted_paths(page)
    if len(painted) != len(leaves):
        raise ValueError('Exported and original glyph counts differ')
    buckets = {}
    for index, leaf in enumerate(painted):
        box = leaf['bounds']
        leaf['bounds'] = [box[0]+left, box[1]+bottom, box[2]+left, box[3]+bottom]
        for path in leaf['paths']:
            # Build new pairs because anchors and handles can share an array.
            path['points'] = [[[xy[0]+left, xy[1]+bottom] for xy in point] for point in path['points']]
        box = leaf['bounds']
        key = (round((box[0]+box[2])/.04), round((box[1]+box[3])/.04))
        buckets.setdefault(key, []).append(index)
    used = set()
    for leaf in leaves:
        box = leaf['bounds']
        key = (round((box[0]+box[2])/.04), round((box[1]+box[3])/.04))
        candidates = [i for dx in (-1,0,1) for dy in (-1,0,1)
                      for i in buckets.get((key[0]+dx,key[1]+dy), []) if i not in used]
        candidates = [(max(abs(a-b) for a,b in zip(box,painted[i]['bounds'])), i) for i in candidates]
        if not candidates or min(candidates)[0] > .005:
            raise ValueError('Exported glyph bounds differ from the source')
        error, index = min(candidates)
        used.add(index)
        paths = painted[index]['paths']
        exported_box = painted[index]['bounds']
        sx = (box[2]-box[0])/max(1e-8,exported_box[2]-exported_box[0])
        sy = (box[1]-box[3])/max(1e-8,exported_box[1]-exported_box[3])
        color = leaf['paths'][0]['color']
        if any(path['color'] != color for path in leaf['paths']):
            raise ValueError('Compound glyph has different path colors')
        for path in paths:
            # The PDF print stream rounds coordinates. Restore each glyph's
            # measured bounds before rasterization, keeping the original size.
            path['points'] = [[[box[0]+(xy[0]-exported_box[0])*sx,
                                box[3]+(xy[1]-exported_box[3])*sy] for xy in point]
                              for point in path['points']]
            path['color'] = color
        leaf['paths'] = paths
    return roots
