/* Independent edit actions. The existing translation/image host stays intact. */
function TextToolsEditDispatch(action, request) {
    function json(value) {
        if (value === null || typeof value === 'undefined') return 'null';
        if (typeof value === 'string') return '"' + value.replace(/\\/g, '\\\\').replace(/"/g, '\\"').replace(/\r/g, '\\r').replace(/\n/g, '\\n').replace(/\t/g, '\\t').replace(/[\x00-\x1f]/g, function(c) {
            return '\\u' + ('0000' + c.charCodeAt(0).toString(16)).slice(-4);
        }) + '"';
        if (typeof value === 'number' || typeof value === 'boolean') return String(value);
        var parts = [], key;
        if (value instanceof Array) {
            if (value.length && typeof value[0] === 'number') return '[' + value.join(',') + ']';
            for (key = 0; key < value.length; key++) parts.push(json(value[key]));
            return '[' + parts.join(',') + ']';
        }
        for (key in value) if (value.hasOwnProperty(key)) parts.push(json(key) + ':' + json(value[key]));
        return '{' + parts.join(',') + '}';
    }
    function fail(message) { throw new Error(message); }
    function live() {
        if (request.cancelPath && new File(request.cancelPath).exists) fail('任务已取消。');
    }
    var usableItems = {}, usableLayers = [];
    function usable(item) {
        var parent = item;
        while (parent && parent.typename !== 'Document') {
            var isLayer = parent.typename === 'Layer', id = isLayer ? null : String(parent.uuid);
            if (id && usableItems[id]) return;
            if (isLayer) {
                for (var layerIndex = 0; layerIndex < usableLayers.length; layerIndex++)
                    if (usableLayers[layerIndex] === parent) return;
            }
            if (parent.locked || parent.hidden || parent.typename === 'Layer' && !parent.visible)
                fail('请先解锁并显示选中文字所在的图层或组。');
            if (parent.typename === 'GroupItem' && parent.clipped)
                fail('请进入剪切组，单独选择里面需要处理的文字。');
            if (typeof parent.opacity === 'number' && parent.opacity !== 100)
                fail('请选择不带透明度或混合效果的普通文字。');
            if (id) usableItems[id] = true;
            else if (isLayer) usableLayers.push(parent);
            parent = parent.parent;
        }
    }
    function selection(doc) {
        var items = doc.selection;
        if (!items || items.typename === 'TextRange' || !items.length)
            fail('请用选择工具选中需要处理的文字对象。');
        var roots = [], seen = {};
        for (var i = 0; i < items.length; i++) {
            var item = items[i], id = String(item.uuid);
            if (!id || id === 'undefined') fail('选中对象缺少安全标识。');
            if (!seen[id]) { roots.push(item); seen[id] = true; }
            usable(item);
        }
        // Direct selection of individual anchors must not replace a whole glyph.
        for (i = 0; i < roots.length; i++) {
            var parent = roots[i].parent;
            while (parent && parent.typename !== 'Document') {
                if (seen[String(parent.uuid)]) fail('选区包含重复的父组和子对象，请重新选择。');
                parent = parent.parent;
            }
        }
        return roots;
    }
    function selectionKey(doc) {
        var items = selection(doc), ids = [];
        for (var i = 0; i < items.length; i++) ids.push(String(items[i].uuid));
        return ids.sort().join('|');
    }
    function collectText(item, frames) {
        usable(item);
        if (item.typename === 'GroupItem') {
            for (var i = 0; i < item.pageItems.length; i++)
                if (item.pageItems[i].parent === item) collectText(item.pageItems[i], frames);
            return;
        }
        if (item.typename !== 'TextFrame') fail('合并文字请只选择可编辑文字或纯文字组。');
        if ((item.kind !== TextType.POINTTEXT && item.kind !== TextType.AREATEXT) || item.story.textFrames.length !== 1)
            fail('请选择独立的点文字或区域文字。路径文字和串接文字请分开处理。');
        if (item.textSelection && item.textSelection.length &&
            String(item.textSelection[0].contents) !== String(item.contents))
            fail('请用选择工具选中整个文字框。');
        if (!String(item.contents).replace(/\s/g, '')) fail('选中的文字框为空。');
        frames.push(item);
    }
    function mergeBasis(frame) {
        var m = frame.matrix, det = m.mValueA * m.mValueD - m.mValueB * m.mValueC;
        if (!isFinite(det) || Math.abs(det) < 0.000001) fail('文字变换无效，无法安全合并。');
        return {a:m.mValueA,b:m.mValueB,c:m.mValueC,d:m.mValueD,det:det,orientation:frame.orientation,
            vertical:frame.orientation === TextOrientation.VERTICAL};
    }
    function sameMergeBasis(a, b) {
        return a.orientation === b.orientation && Math.abs(a.a-b.a) < 0.0005 && Math.abs(a.b-b.b) < 0.0005 &&
            Math.abs(a.c-b.c) < 0.0005 && Math.abs(a.d-b.d) < 0.0005;
    }
    function mergeAxes(basis, point) {
        var x = (basis.d * point[0] - basis.c * point[1]) / basis.det;
        var y = (basis.a * point[1] - basis.b * point[0]) / basis.det;
        return basis.vertical ? {inline:-y, block:-x} : {inline:x, block:-y};
    }
    function mergeAnchor(frame, basis, size) {
        if (frame.kind === TextType.POINTTEXT) return frame.anchor.slice(0);
        // Area text has no point anchor. Use the leading corner of its path,
        // projected onto the original text axes, to place the new point text.
        var points = frame.textPath.pathPoints;
        if (points.length !== 4 || frame.rowCount > 1 || frame.columnCount > 1)
            fail('请先将复杂区域文字拆成普通文字框再合并。');
        var inline = Infinity, block = Infinity;
        for (var i = 0; i < points.length; i++) {
            var axes = mergeAxes(basis, points[i].anchor);
            inline = Math.min(inline, axes.inline);
            block = Math.min(block, axes.block);
        }
        block += size * (basis.vertical ? 0.5 : 0.85);
        var x = basis.vertical ? -block : inline, y = basis.vertical ? -inline : -block;
        return [basis.a*x + basis.c*y, basis.b*x + basis.d*y];
    }
    function positionMergedText(output, basis, anchor) {
        if (Math.abs(basis.a-1) < 0.00001 && Math.abs(basis.b) < 0.00001 &&
            Math.abs(basis.c) < 0.00001 && Math.abs(basis.d-1) < 0.00001) return;
        var matrix = app.getIdentityMatrix();
        matrix.mValueA = basis.a; matrix.mValueB = basis.b;
        matrix.mValueC = basis.c; matrix.mValueD = basis.d;
        output.transform(matrix, true, false, false, false, 100, Transformation.CENTER);
        var moved = output.anchor;
        output.translate(anchor[0]-moved[0], anchor[1]-moved[1]);
        if (!sameMergeBasis(basis, mergeBasis(output))) fail('无法保留原文字方向，已保留原文字。');
        moved = output.anchor;
        if (Math.abs(moved[0]-anchor[0]) > 0.03 || Math.abs(moved[1]-anchor[1]) > 0.03)
            fail('无法保留文字位置，已保留原文字。');
    }
    function merge(doc) {
        var roots = selection(doc), frames = [], i, j;
        for (i = 0; i < roots.length; i++) collectText(roots[i], frames);
        if (frames.length < 2) fail('请至少选择两个文字框，再点击合并文字。');
        var basis = mergeBasis(frames[0]), totalChars = 0, decorated = [];
        for (i = 0; i < frames.length; i++) {
            live();
            var frame = frames[i], lineCount = frame.lines.length;
            if (!sameMergeBasis(basis, mergeBasis(frame)))
                fail('请将方向、角度或变换不同的文字框分开合并。');
            totalChars += frame.contents.length;
            if (totalChars > 120000) fail('文字过多，请分几组进行合并。');
            // Overset area text would lose unseen content when read as lines.
            var visibleEnd = lineCount ? frame.lines[lineCount - 1].end : frame.textRange.start;
            if (!lineCount || String(frame.contents).slice(visibleEnd - frame.textRange.start).replace(/\s/g, ''))
                fail('区域文字有溢出内容，请先扩大文字框后合并。');
            var size = Number(frame.textRange.characters[0].characterAttributes.size) || 12;
            var anchor = mergeAnchor(frame, basis, size), axes = mergeAxes(basis, anchor);
            decorated.push({frame:frame, anchor:anchor, inline:axes.inline, block:axes.block, lines:lineCount,
                singlePoint:lineCount === 1 && frame.kind === TextType.POINTTEXT, order:i});
        }
        decorated.sort(function(a, b) { return a.block - b.block || a.inline - b.inline || a.order - b.order; });
        var joinInline = basis.vertical || Math.abs(basis.b) > 0.0005 || Math.abs(basis.c) > 0.0005 || basis.a < 0;
        var groups = [];
        for (i = 0; i < decorated.length; i++) {
            var entry = decorated[i], group = groups.length ? groups[groups.length-1] : null;
            // An aligned sequence of independent point frames is one column
            // (or one baseline for rotated text). Preserve separate columns.
            if (joinInline && group && entry.singlePoint && group[0].singlePoint &&
                Math.abs(entry.block-group[0].block) < 0.5 &&
                entry.frame.textRange.paragraphAttributes.justification === Justification.LEFT &&
                group[0].frame.textRange.paragraphAttributes.justification === Justification.LEFT) group.push(entry);
            else groups.push([entry]);
        }
        for (i = 0; i < groups.length; i++) groups[i].sort(function(a,b) { return a.inline - b.inline || a.order - b.order; });
        var firstEntry = groups[0][0], first = firstEntry.frame, output = null, backups = [], expected = [];
        try {
            live();
            output = first.parent.textFrames.pointText(firstEntry.anchor, basis.orientation);
            output.move(first, ElementPlacement.PLACEBEFORE);
            output.name = '合并文字';
            // Assemble contents first. Insertion-point assignment can replace
            // an adjacent run in some Illustrator builds, so apply run styles
            // separately after the final text is stable.
            var runs = [], offset = 0, leadingChanges = [], lineJustifications = [];
            for (i = 0; i < groups.length; i++) {
                group = groups[i];
                if (i > 0 && groups[i-1][0].singlePoint && group[0].singlePoint) {
                    var leading = group[0].block - groups[i-1][0].block;
                    // Illustrator's vertical leading advances after the current
                    // column. Horizontal leading applies to the following line.
                    if (leading > 0.01) leadingChanges.push({index:expected.length-(basis.vertical?1:0), value:leading});
                }
                for (var member = 0; member < group.length; member++) {
                    var source = group[member].frame, sourceStart = source.textRange.start;
                    for (j = 0; j < group[member].lines; j++) {
                        live();
                        var line = source.lines[j], content = String(line.contents).replace(/[\r\n]+$/g, '');
                        if (member > 0) {
                            var last = expected.length-1, tail = expected[last];
                            var space = /[A-Za-z0-9]$/.test(tail) && /^[A-Za-z0-9]/.test(content) ? ' ' : '';
                            expected[last] += space + content;
                            offset += space.length;
                        } else {
                            if (expected.length) offset++;
                            expected.push(content);
                            lineJustifications.push(line.paragraphAttributes.justification);
                        }
                        runs.push({source:source, start:line.start-sourceStart,
                            length:content.length, offset:offset});
                        offset += content.length;
                    }
                }
            }
            output.contents = expected.join('\r');
            // Width must precede color: assigning width after NoColor can make
            // Illustrator render an unintended black stroke (the getter lies).
            var characterNames = ['size','textFont','fillColor','strokeWeight','strokeColor','leading',
                'autoLeading','tracking','horizontalScale','verticalScale','baselineShift','underline','strikeThrough'];
            for (i = 0; i < runs.length; i++) {
                var run = runs[i];
                for (j = 0; j < run.length; j++) {
                    if (j % 64 === 0) live();
                    var from = run.source.textRange.characters[run.start+j].characterAttributes;
                    var to = output.textRange.characters[run.offset+j].characterAttributes;
                    for (var k = 0; k < characterNames.length; k++) {
                        var name = characterNames[k];
                        try { var value = from[name]; if (typeof value !== 'undefined') to[name] = value; } catch (ignored) {}
                    }
                }
            }
            for (i = 0; i < lineJustifications.length && i < output.paragraphs.length; i++) {
                var justification = lineJustifications[i];
                if (justification === Justification.LEFT || justification === Justification.CENTER || justification === Justification.RIGHT)
                    output.paragraphs[i].paragraphAttributes.justification = justification;
            }
            for (i = 0; i < leadingChanges.length; i++) {
                var change = leadingChanges[i], range = output.lines[change.index];
                if (!range) continue;
                range.characterAttributes.autoLeading = false;
                range.characterAttributes.leading = change.value;
            }
            if (String(output.contents) !== expected.join('\r')) fail('合并结果不完整，已保留原文字。');
            positionMergedText(output, basis, firstEntry.anchor);
            // Backups stay in their original parent/stacking locations until
            // the destructive part has completed.
            for (i = 0; i < frames.length; i++) {
                var copy = frames[i].duplicate(frames[i], ElementPlacement.PLACEAFTER);
                backups.push({copy:copy, original:frames[i]});
                copy.hidden = true;
            }
            live();
            for (i = 0; i < frames.length; i++) frames[i].remove();
        } catch (error) {
            if (output) try { output.remove(); } catch (ignored) {}
            for (i = 0; i < backups.length; i++) {
                try { if (backups[i].original.parent) backups[i].copy.remove(); }
                catch (ignored) { try { backups[i].copy.hidden = false; } catch (ignore) {} }
            }
            throw error;
        }
        for (i = 0; i < backups.length; i++) try { backups[i].copy.remove(); } catch (ignored) {}
        try { doc.selection = [output]; } catch (ignored) {}
        return {ok:true, count:frames.length};
    }
    function colorData(color) {
        if (color.typename === 'RGBColor') return {kind:'rgb', values:[color.red,color.green,color.blue]};
        if (color.typename === 'CMYKColor') return {kind:'cmyk', values:[color.cyan,color.magenta,color.yellow,color.black]};
        if (color.typename === 'GrayColor') return {kind:'gray', values:[color.gray]};
        fail('化曲还文暂支持实色文字，请单独选择普通实色转曲字。');
    }
    function pathData(path, pointBudget, bulk, checkSelection) {
        live();
        usable(path);
        if (!path.closed || !path.filled || path.stroked || path.clipping ||
            path.blendingMode !== BlendModes.NORMAL)
            fail('请先选择闭合、实色填充的普通转曲文字。');
        var points = [], selectedPoints = 0, pathPoints = path.pathPoints, pointCount = pathPoints.length;
        pointBudget.count += pointCount;
        if (pointBudget.count > 120000) fail('路径过于复杂，请分段还文。');
        function readPoint(point) {
            var anchor = point.anchor, left = point.leftDirection, right = point.rightDirection;
            points.push(anchor[0],anchor[1],left[0],left[1],right[0],right[1]);
        }
        var middle = Math.floor(pointCount / 2);
        // Bulk capture still checks direct selections, but only samples curves.
        // Native perimeter and signed area catch changes between the samples.
        if (checkSelection || !bulk) {
            for (var i = 0; i < pointCount; i++) {
                if (i % 64 === 0) live();
                var point = pathPoints[i];
                if (checkSelection) {
                    var chosen = point.selected;
                    if (chosen === PathPointSelection.ANCHORPOINT) selectedPoints++;
                    else if (chosen !== PathPointSelection.NOSELECTION)
                        fail('请用选择工具选中完整的转曲文字。');
                }
                if (!bulk || i === 0 || i === middle || i === pointCount - 1) readPoint(point);
            }
            if (selectedPoints && selectedPoints !== pointCount)
                fail('请用选择工具选择完整轮廓，不能只选择部分锚点。');
        } else if (pointCount) {
            readPoint(pathPoints[0]);
            if (middle > 0) readPoint(pathPoints[middle]);
            if (pointCount - 1 > middle) readPoint(pathPoints[pointCount - 1]);
        }
        var result = {evenodd:path.evenodd, color:colorData(path.fillColor)};
        if (bulk) {
            result.count = pointCount;
            result.samples = points;
            result.perimeter = Number(path.length);
            result.area = Number(path.area);
        } else result.points = points.join(',');
        return result;
    }
    function outlineData(item, budget, bulk, checkSelection) {
        usable(item);
        var data = {uuid:String(item.uuid), parent:String(item.parent.uuid || item.parent.name),
            type:item.typename, bounds:item.visibleBounds.slice(0), children:[]};
        if (item.typename === 'GroupItem') {
            if (item.blendingMode !== BlendModes.NORMAL) fail('请先选择普通转曲文字。');
            var children = item.pageItems, childCount = children.length;
            for (var i = 0; i < childCount; i++)
                if (children[i].parent === item) data.children.push(outlineData(children[i],budget,bulk,checkSelection));
        } else if (item.typename === 'CompoundPathItem') {
            data.paths = [];
            var paths = item.pathItems, pathCount = paths.length;
            for (i = 0; i < pathCount; i++) data.paths.push(pathData(paths[i],budget,bulk,checkSelection));
        } else if (item.typename === 'PathItem') {
            data.paths = [pathData(item,budget,bulk,checkSelection)];
        } else fail('化曲还文请只选择转曲路径或转曲文字组。');
        return data;
    }
    function exportOutline(doc, path) {
        live();
        var target = new File(path), cancelled = new File(request.cancelPath);
        if (target.parent.fsName !== cancelled.parent.fsName || target.name !== 'outline-export.ai')
            fail('还文导出路径无效。');
        doc.exportSelectionAsAi(target);
        live();
        if (!target.exists || target.length > 48 * 1024 * 1024)
            fail('还文导出没有完成。');
    }
    function outlineTarget(item) {
        return {item:item, uuid:String(item.uuid)};
    }
    function targetItem(target) {
        try {
            if (String(target.item.uuid) === target.uuid && target.item.parent) return target.item;
        } catch (removed) {}
        return null;
    }
    function newRestore(doc) {
        var now = new Date().getTime(), items = selection(doc), targets = [];
        if (items.length > 500) fail('选中对象过多，请按段落还文。');
        for (var key in sessions) if (now - sessions[key].created > 1200000) delete sessions[key];
        for (var i = 0; i < items.length; i++) targets.push(outlineTarget(items[i]));
        return {doc:doc, targets:targets, created:now,
            token:String(now) + '-' + String(Math.random()).slice(2)};
    }
    function restoreState() {
        var state = sessions[request.token];
        if (!state || !state.targets) fail('找不到本次选中的原对象。');
        for (var i = 0; i < app.documents.length; i++)
            if (app.documents[i] === state.doc) return state;
        fail('原文档已关闭，本次还文已结束。');
    }
    function capture(state, initial, forceLegacy) {
        var doc = state.doc, records = [], targets = [], budget = {count:0};
        // Only the first call can use native export. Follow-up reads must
        // never borrow or change the Illustrator selection.
        var bulk = initial && !forceLegacy && !!request.vectorPath && !!request.cancelPath &&
            typeof doc.exportSelectionAsAi === 'function';
        for (var i = 0; i < state.targets.length; i++) {
            var target = state.targets[i], item = targetItem(target);
            live();
            if (!item) continue;
            try { records.push(outlineData(item,budget,bulk,initial)); }
            catch (changed) {
                live();
                if (initial) throw changed;
                continue;
            }
            targets.push(target);
        }
        if (!records.length) fail('原选区中的轮廓已删除、锁定或改形。');
        var vectorPath = null;
        if (bulk) {
            try { exportOutline(doc, request.vectorPath); }
            catch (unsupported) { live(); return capture(state,initial,true); }
            vectorPath = request.vectorPath;
        }
        var preferred = [], seen = {}, limit = Math.min(doc.textFrames.length,1000);
        for (i = 0; i < limit; i++) {
            try {
                var name = String(doc.textFrames[i].textRange.characterAttributes.textFont.name);
                if (!seen[name]) { preferred.push(name); seen[name] = true; }
            } catch (ignored) {}
        }
        state.snapshots = records;
        state.snapshotTargets = targets;
        state.bulk = bulk;
        sessions[state.token] = state;
        return {ok:true, available:false, token:state.token, roots:records,
            preferredFonts:preferred, vectorPath:vectorPath};
    }
    var moveTolerance = 0.025; // Illustrator can round stored path coordinates during a move.
    function sameCoordinates(before, after, dx, dy) {
        if (before.length !== after.length) return false;
        for (var i = 0; i < before.length; i++)
            if (Math.abs(Number(after[i]) - Number(before[i]) - (i % 2 ? dy : dx)) > moveTolerance)
                return false;
        return true;
    }
    function sameMeasurement(before, after) {
        return Math.abs(after - before) <= moveTolerance + Math.abs(before) * 0.0001;
    }
    function sameOutline(before, after, dx, dy, bulk) {
        if (before.uuid !== after.uuid || before.type !== after.type ||
            !sameCoordinates(before.bounds,after.bounds,dx,dy) ||
            before.children.length !== after.children.length) return false;
        if (before.paths) {
            if (!after.paths || before.paths.length !== after.paths.length) return false;
            for (var i = 0; i < before.paths.length; i++) {
                var a = before.paths[i], b = after.paths[i];
                if (a.evenodd !== b.evenodd || json(a.color) !== json(b.color)) return false;
                if (bulk) {
                    if (a.count !== b.count || !sameMeasurement(a.perimeter,b.perimeter) ||
                        !sameMeasurement(a.area,b.area) || !sameCoordinates(a.samples,b.samples,dx,dy))
                        return false;
                } else if (!sameCoordinates(a.points.split(','),b.points.split(','),dx,dy)) return false;
            }
        }
        for (var j = 0; j < before.children.length; j++)
            if (!sameOutline(before.children[j],after.children[j],dx,dy,bulk)) return false;
        return true;
    }
    function resolveRestoreTargets(targets, snapshots, bulk) {
        var available = [], count = 0;
        for (var i = 0; i < targets.length; i++) {
            live();
            var item = targetItem(targets[i]), current;
            if (item) {
                try { current = outlineData(item,{count:0},bulk,false); }
                catch (changed) { live(); item = null; }
            }
            if (item) {
                var before = snapshots[i];
                var dx = current.bounds[0] - before.bounds[0], dy = current.bounds[1] - before.bounds[1];
                if (isFinite(dx) && isFinite(dy) && sameOutline(before,current,dx,dy,bulk)) {
                    available.push({item:item, dx:dx, dy:dy});
                    count++;
                    continue;
                }
            }
            available.push(null);
        }
        if (!count) fail('原轮廓已删除、锁定或改形，没有可替换的对象。');
        return {items:available, skipped:available.length-count};
    }
    function selectedIds(doc) {
        var selected = doc.selection, ids = {};
        if (selected && selected.typename !== 'TextRange')
            for (var i = 0; i < selected.length; i++) ids[String(selected[i].uuid)] = true;
        return ids;
    }
    function selectReplacements(frames) {
        for (var i = 0; i < frames.length; i++)
            try { frames[i].selected = true; } catch (ignored) {}
    }
    function makeColor(value) {
        var color;
        if (value.kind === 'rgb') {
            color = new RGBColor(); color.red=value.values[0]; color.green=value.values[1]; color.blue=value.values[2];
        } else if (value.kind === 'cmyk') {
            color = new CMYKColor(); color.cyan=value.values[0]; color.magenta=value.values[1];
            color.yellow=value.values[2]; color.black=value.values[3];
        } else if (value.kind === 'gray') {
            color = new GrayColor(); color.gray=value.values[0];
        } else fail('还文结果颜色无效。');
        return color;
    }
    function textInkBounds(frame) {
        // Text-frame bounds include font sidebearings/ascent. Measure a
        // short-lived outline duplicate to align the actual visible glyphs.
        var duplicate = frame.duplicate(frame,ElementPlacement.PLACEAFTER), outline = null;
        try {
            outline = duplicate.createOutline();
            return outline.visibleBounds.slice(0);
        } finally {
            if (outline) outline.remove();
            else try { duplicate.remove(); } catch (ignored) {}
        }
    }
    function fitTextInk(frame, target) {
        var box;
        try { box = textInkBounds(frame); } catch (error) { box = frame.visibleBounds.slice(0); }
        var sx = (target[2] - target[0]) / Math.max(0.001, box[2] - box[0]);
        var sy = (target[1] - target[3]) / Math.max(0.001, box[1] - box[3]);
        if (sx <= 0 || sy <= 0 || box[2] <= box[0] || box[1] <= box[3]) {
            frame.translate(target[0] - box[0], target[1] - box[1]);
            return;
        }
        if (app.coordinateSystem === CoordinateSystem.DOCUMENTCOORDINATESYSTEM &&
            typeof Transformation.DOCUMENTORIGIN !== 'undefined') {
            // Align the measured ink in document coordinates with one affine
            // transform. Point text does not reflow under this transform.
            var matrix = app.getIdentityMatrix();
            matrix.mValueA = sx;
            matrix.mValueD = sy;
            matrix.mValueTX = target[0] - sx * box[0];
            matrix.mValueTY = target[1] - sy * box[1];
            frame.transform(matrix, true, false, false, false, 100, Transformation.DOCUMENTORIGIN);
        } else {
            frame.resize(sx * 100, sy * 100, true, true, true, true, 100, Transformation.TOPLEFT);
            try { box = textInkBounds(frame); } catch (error) { box = frame.visibleBounds.slice(0); }
            frame.translate(target[0] - box[0], target[1] - box[1]);
        }
    }
    function commit(state) {
        if (!state.snapshots) fail('本次任务没有可替换的轮廓。');
        var resolved = resolveRestoreTargets(state.snapshotTargets,state.snapshots,state.bulk);
        var roots = resolved.items, selected = selectedIds(state.doc), i;
        if (!request.rows || !request.rows.length)
            fail('选区没有可用于还文的可见轮廓。');
        var fonts = {}, covered = {}, created = [], backups = [], reselect = [];
        for (i = 0; i < request.rows.length; i++) {
            var row = request.rows[i];
            if (typeof row.text !== 'string' || !row.text.replace(/\s/g,'') || row.text.length > 24000 ||
                !isFinite(row.size) || row.size <= 0 || row.size > 1296 || !row.bounds || row.bounds.length !== 4 ||
                Math.floor(row.rootIndex) !== row.rootIndex || row.rootIndex < 0 || row.rootIndex >= roots.length)
                fail('还文结果包含无效的对象数据。');
            for (var j = 0; j < 4; j++) if (!isFinite(row.bounds[j])) fail('还文位置无效。');
            if (!roots[row.rootIndex]) continue;
            covered[row.rootIndex] = true;
            var wide = /[\u2e80-\uffef]/.test(row.text);
            var fontKey = '_' + row.font + (wide ? ':wide' : ':latin');
            if (!fonts.hasOwnProperty(fontKey)) {
                var fallback = wide ? ['MicrosoftYaHei','SimSun','AdobeSongStd-Light'] : ['ArialMT','SegoeUI'];
                var candidates = (row.fonts || [row.font]).concat(fallback), available = null;
                for (j = 0; j < candidates.length && !available; j++)
                    if (candidates[j]) try { available = app.textFonts.getByName(candidates[j]); } catch (ignored) {}
                fonts[fontKey] = available;
            }
        }
        for (i = 0; i < roots.length; i++)
            if (roots[i] && !covered[i]) fail('还文结果没有覆盖完整选区。');
        try {
            for (i = 0; i < request.rows.length; i++) {
                live();
                row = request.rows[i];
                var target = roots[row.rootIndex];
                if (!target) continue;
                var root = target.item, box = row.bounds;
                var bounds = [box[0]+target.dx,box[1]+target.dy,box[2]+target.dx,box[3]+target.dy];
                var tf = root.layer.textFrames.pointText([bounds[0],bounds[1]]);
                created.push(tf);
                if (selected[state.snapshots[row.rootIndex].uuid]) reselect.push(tf);
                tf.move(root,ElementPlacement.PLACEBEFORE);
                tf.name = '化曲还文';
                tf.contents = row.text;
                var ca = tf.textRange.characterAttributes;
                var available = fonts['_' + row.font + (/[\u2e80-\uffef]/.test(row.text) ? ':wide' : ':latin')];
                if (available) ca.textFont = available;
                ca.size = row.size;
                ca.fillColor = makeColor(row.color); ca.strokeColor = new NoColor();
                ca.tracking = isFinite(row.tracking) ? row.tracking : 0;
                ca.horizontalScale = 100; ca.verticalScale = 100;
                tf.textRange.paragraphAttributes.justification = Justification.LEFT;
                fitTextInk(tf, bounds);
                if (String(tf.contents) !== row.text) fail('还文结果不完整。');
            }
            for (i = 0; i < roots.length; i++) if (roots[i]) {
                var original = roots[i].item;
                var copy = original.duplicate(original,ElementPlacement.PLACEAFTER);
                copy.hidden = true;
                backups.push({copy:copy, original:original});
            }
            live();
            for (i = 0; i < backups.length; i++) backups[i].original.remove();
            for (i = 0; i < backups.length; i++) backups[i].copy.remove();
            selectReplacements(reselect);
            delete sessions[request.token];
            var usedFonts = [], fontNames = {};
            for (var fontKey in fonts) if (fonts.hasOwnProperty(fontKey) && fonts[fontKey]) {
                var fontName = String(fonts[fontKey].name);
                if (!fontNames[fontName]) { usedFonts.push(fontName); fontNames[fontName] = true; }
            }
            return {ok:true, count:created.length, skipped:state.targets.length-roots.length+resolved.skipped, fontsUsed:usedFonts};
        } catch (error) {
            for (i = 0; i < created.length; i++) try { created[i].remove(); } catch (ignored) {}
            for (i = 0; i < backups.length; i++) {
                try { if (backups[i].original.parent) backups[i].copy.remove(); }
                catch (ignored) { try { backups[i].copy.hidden=false; } catch (ignore) {} }
            }
            throw error;
        }
    }
    var recordCharacterNames = ['size','leading','autoLeading','tracking','kerningMethod',
        'horizontalScale','verticalScale','baselineShift','underline','strikeThrough',
        'capitalization','ligature','discretionaryLigature','contextualLigature','figureStyle',
        'proportionalMetrics','tsume','akiLeft','akiRight','strokeWeight','overprintFill','overprintStroke'];
    var recordParagraphNames = ['justification','firstLineIndent','leftIndent','rightIndent',
        'spaceBefore','spaceAfter','autoLeadingAmount','hyphenation','singleWordJustification'];
    function storedColor(color) {
        if (color.typename === 'NoColor') return {kind:'none'};
        return colorData(color);
    }
    function enumerationType(name) {
        if (name === 'justification') return Justification;
        if (name === 'kerningMethod') return AutoKernType;
        if (name === 'capitalization') return FontCapsOption;
        if (name === 'figureStyle') return FigureStyleType;
        return null;
    }
    function attributeValues(attributes, names) {
        var values = {};
        for (var i = 0; i < names.length; i++) {
            try {
                var value = attributes[names[i]];
                if (typeof value === 'number' || typeof value === 'boolean') values[names[i]] = value;
                else if (enumerationType(names[i])) values[names[i]] = {enumeration:String(value)};
            } catch (ignored) {}
        }
        return values;
    }
    function editableRecord(frame) {
        if ((frame.kind !== TextType.POINTTEXT && frame.kind !== TextType.AREATEXT) || frame.orientation !== TextOrientation.HORIZONTAL ||
            frame.story.textFrames.length !== 1) fail('该文字类型使用原生转曲。');
        var matrix = frame.matrix;
        if (Math.abs(matrix.mValueB) > 0.00001 || Math.abs(matrix.mValueC) > 0.00001 ||
            matrix.mValueA <= 0 || matrix.mValueD <= 0) fail('变形文字使用原生转曲。');
        var characters = frame.textRange.characters, runs = [], prior = null, key = '';
        if (characters.length > 24000) fail('文字过长，请分段转曲。');
        for (var i = 0; i < characters.length; i++) {
            if (i % 64 === 0) live();
            var ca = characters[i].characterAttributes;
            var style = attributeValues(ca,recordCharacterNames);
            style.font = String(ca.textFont.name);
            style.fill = storedColor(ca.fillColor);
            style.stroke = storedColor(ca.strokeColor);
            if (String(ca.kerningMethod) === 'AutoKernType.NOAUTOKERN')
                style.manualKerning = characters[i].kerning;
            var current = json(style);
            if (current === key) prior.length++;
            else { prior = {start:i,length:1,style:style}; runs.push(prior); key = current; }
        }
        var paragraphs = [];
        for (i = 0; i < frame.paragraphs.length; i++) {
            var paragraph = frame.paragraphs[i];
            paragraphs.push({start:paragraph.start-frame.textRange.start,
                values:attributeValues(paragraph.paragraphAttributes,recordParagraphNames)});
        }
        var record = {uuid:String(frame.uuid), text:String(frame.contents), name:String(frame.name),
            note:String(frame.note), runs:runs, paragraphs:paragraphs, kind:frame.kind === TextType.AREATEXT ? 'area' : 'point'};
        if (frame.kind === TextType.AREATEXT) {
            var shape = frame.textPath, points = [];
            if (!shape.closed || shape.filled || shape.stroked) fail('带边框效果的文字使用原生转曲。');
            for (i = 0; i < shape.pathPoints.length; i++) {
                var point = shape.pathPoints[i];
                points.push([point.anchor.slice(0),point.leftDirection.slice(0),point.rightDirection.slice(0)]);
            }
            record.textPath = points;
        } else record.anchor = frame.anchor.slice(0);
        return record;
    }
    function prepareRecord(doc) {
        var roots = selection(doc), frames = [], records = [], i;
        try {
            for (i = 0; i < roots.length; i++) collectText(roots[i],frames);
            if (!frames.length || frames.length > 500) return {ok:true,recordable:false};
            for (i = 0; i < frames.length; i++) records.push(editableRecord(frames[i]));
        } catch (unsupported) {
            live();
            return prepareLegacyEmbedding(doc,roots);
        }
        var token = String(new Date().getTime()) + '-' + String(Math.random()).slice(2);
        sessions[token] = {doc:doc, key:selectionKey(doc), created:new Date().getTime(), editable:records};
        return {ok:true,recordable:true,token:token,frames:records};
    }
    var selectedItemIndex = null;
    function findItem(doc, uuid) {
        if (!selectedItemIndex) {
            selectedItemIndex = {};
            function visit(item) {
                live();
                selectedItemIndex[String(item.uuid)] = item;
                if (item.typename !== 'GroupItem') return;
                var children = item.pageItems;
                for (var i = 0, count = children.length; i < count; i++)
                    if (children[i].parent === item) visit(children[i]);
            }
            var roots = selection(doc);
            for (var i = 0; i < roots.length; i++) visit(roots[i]);
        }
        return selectedItemIndex[uuid] || null;
    }
    function outlineSignature(item) {
        var bounds = item.visibleBounds, width = bounds[2]-bounds[0], height = bounds[1]-bounds[3];
        if (width <= 0 || height <= 0) fail('轮廓范围无效。');
        var values = [];
        function visit(node) {
            values.push(node.typename);
            if (node.typename === 'GroupItem') {
                for (var i = 0; i < node.pageItems.length; i++)
                    if (node.pageItems[i].parent === node) visit(node.pageItems[i]);
            } else if (node.typename === 'CompoundPathItem') {
                for (i = 0; i < node.pathItems.length; i++) visit(node.pathItems[i]);
            } else if (node.typename === 'PathItem') {
                values.push(node.pathPoints.length,String(node.closed),String(node.evenodd),json(storedColor(node.fillColor)));
                for (i = 0; i < node.pathPoints.length; i++) {
                    var point = node.pathPoints[i], coordinates = [point.anchor,point.leftDirection,point.rightDirection];
                    for (var j = 0; j < coordinates.length; j++) {
                        values.push(((coordinates[j][0]-bounds[0])/width).toFixed(4));
                        values.push(((coordinates[j][1]-bounds[3])/height).toFixed(4));
                    }
                }
            } else fail('轮廓结构已经改变。');
        }
        visit(item);
        var text = values.join('|'), hash = 2166136261;
        for (var index = 0; index < text.length; index++) {
            hash ^= text.charCodeAt(index);
            hash += (hash<<1)+(hash<<4)+(hash<<7)+(hash<<8)+(hash<<24);
        }
        return ('00000000'+(hash>>>0).toString(16)).slice(-8);
    }
    function checkedSession(doc) {
        var state = sessions[request.token];
        if (!state || state.doc !== doc || state.key !== selectionKey(doc))
            fail('原文档或选区已改变，请重新选择。');
        return state;
    }
    function writeEmbeddedNote(item, note, payload) {
        var expected = note + '\n[TextToolsRestoreData1|' + payload + ']';
        item.note = expected;
        if (String(item.note) !== expected) fail('Illustrator 未完整写入内嵌记录，请分段转曲。');
    }
    function createRecordedOutlines(doc) {
        if (!/^[0-9a-f]{32}$/.test(request.recordId)) fail('转曲记录编号无效。');
        var state = checkedSession(doc), sources = [], backups = [], outlines = [], i;
        if (!(request.embeddedFrames instanceof Array) || request.embeddedFrames.length !== state.editable.length)
            fail('内嵌转曲记录不完整。');
        for (i = 0; i < state.editable.length; i++) {
            if (typeof request.embeddedFrames[i] !== 'string' || !request.embeddedFrames[i].length)
                fail('内嵌转曲记录格式无效。');
            var record = state.editable[i], item = findItem(doc,record.uuid);
            if (!item || json(editableRecord(item)) !== json(record)) fail('转曲前文字已改变，请重新选择。');
            sources.push(item);
        }
        try {
            for (i = 0; i < sources.length; i++) {
                live();
                var backup = sources[i].duplicate(sources[i],ElementPlacement.PLACEAFTER);
                backup.hidden = true;
                backups.push({copy:backup,original:sources[i]});
            }
            for (i = 0; i < sources.length; i++) {
                live();
                var outline = sources[i].createOutline();
                outlines.push(outline);
                var bounds = outline.visibleBounds.slice(0), signature = outlineSignature(outline);
                var note = state.editable[i].note + '\n[TextToolsRestore1|' + request.recordId + '|' +
                    i + '|' + signature + '|' + bounds.join(',') + ']';
                writeEmbeddedNote(outline, note, request.embeddedFrames[i]);
                outline.name = state.editable[i].name;
            }
            live();
            for (i = 0; i < backups.length; i++) backups[i].copy.remove();
            doc.selection = null;
            for (i = 0; i < outlines.length; i++) outlines[i].selected = true;
            delete sessions[request.token];
            return {ok:true,count:outlines.length};
        } catch (error) {
            for (i = 0; i < outlines.length; i++) try { outlines[i].remove(); } catch (ignored) {}
            for (i = 0; i < backups.length; i++) {
                var exists = false;
                try { exists = !!backups[i].original.parent; } catch (ignored) {}
                try {
                    if (exists) backups[i].copy.remove();
                    else backups[i].copy.hidden = false;
                } catch (ignored) {}
            }
            throw error;
        }
    }
    function marker(item) {
        var note = String(item.note || '');
        var markerAt = note.lastIndexOf('[TextToolsRestore1|');
        if (markerAt < 0) return null;
        var match = /^\[TextToolsRestore1\|([0-9a-f]{32})\|(\d+)\|([0-9a-f]{8})\|([^\]]+)\]/.exec(note.slice(markerAt));
        if (!match) return null;
        try { if (outlineSignature(item) !== match[3]) return null; }
        catch (changed) { return null; }
        var bounds = match[4].split(',');
        if (bounds.length !== 4) return null;
        for (var i = 0; i < 4; i++) {
            bounds[i] = Number(bounds[i]);
            if (!isFinite(bounds[i])) return null;
        }
        var info = {recordId:match[1],index:Number(match[2]),signature:match[3],bounds:bounds};
        var dataAt = markerAt + match[0].length;
        while (note.charAt(dataAt) === '\n' || note.charAt(dataAt) === '\r') dataAt++;
        var prefix = '[TextToolsRestoreData1|';
        var end = note.length - 1, start = dataAt + prefix.length;
        if (note.substr(dataAt,prefix.length) === prefix && note.charAt(end) === ']' &&
            end > start && end-start <= 12*1024*1024)
            info.embedded = note.slice(start,end);
        return info;
    }
    function collectRecorded(state, includeShape) {
        var references = [], shapes = [], targets = [], budget = {count:0};
        function collect(item) {
            live();
            var info = marker(item);
            if (info) {
                references.push(info);
                if (includeShape) shapes.push(outlineData(item,budget,true,true));
                targets.push(outlineTarget(item));
                return true;
            }
            if (item.typename !== 'GroupItem') return false;
            var found = false, items = item.pageItems;
            for (var i = 0, n = items.length; i < n; i++) {
                if (items[i].parent !== item) continue;
                if (!collect(items[i])) return false;
                found = true;
            }
            return found;
        }
        for (var i = 0; i < state.targets.length; i++)
            if (!collect(state.targets[i].item)) return false;
        if (!references.length) return false;
        state.recordedShapes = shapes;
        state.recordedTargets = targets;
        state.references = references;
        return true;
    }
    function captureRecorded(doc) {
        var state = newRestore(doc);
        if (!collectRecorded(state,true)) return capture(state,true);
        sessions[state.token] = state;
        return {ok:true,available:true,token:state.token,references:state.references,
            documentPath:documentPath(doc)};
    }
    function prepareLegacyEmbedding(doc, roots) {
        if (roots.length > 500) return {ok:true,recordable:false};
        var state = newRestore(doc);
        if (!collectRecorded(state,false)) return {ok:true,recordable:false};
        state.key = selectionKey(doc);
        sessions[state.token] = state;
        return {ok:true,recordable:false,legacy:true,token:state.token,references:state.references,
            documentPath:documentPath(doc)};
    }
    function embedLegacyHistory(doc) {
        var state = checkedSession(doc), changes = [], i;
        if (!(request.embeddedFrames instanceof Array) || request.embeddedFrames.length !== state.references.length)
            fail('内嵌转曲记录不完整。');
        for (i = 0; i < state.references.length; i++) {
            live();
            var payload = request.embeddedFrames[i];
            if (payload === null) continue;
            var item = targetItem(state.recordedTargets[i]), before = state.references[i];
            var current = item && marker(item);
            if (!current || current.recordId !== before.recordId || current.index !== before.index ||
                current.signature !== before.signature || current.embedded !== before.embedded)
                fail('原轮廓已经改变，请重新选择。');
            var original = String(item.note);
            var keyAt = original.lastIndexOf('[TextToolsRestore1|'), keyEnd = original.indexOf(']',keyAt);
            changes.push({item:item, original:original, note:original+'\n'+original.slice(keyAt,keyEnd+1), payload:payload});
        }
        try {
            for (i = 0; i < changes.length; i++) {
                live();
                writeEmbeddedNote(changes[i].item,changes[i].note,changes[i].payload);
            }
        } catch (error) {
            for (var j = Math.min(i,changes.length-1); j >= 0; j--)
                try { changes[j].item.note = changes[j].original; } catch (ignored) {}
            throw error;
        }
        delete sessions[request.token];
        return {ok:true,count:changes.length};
    }
    function documentPath(doc) {
        try {
            var file = doc.fullName;
            return file && file.exists ? String(file.fsName) : null;
        } catch (unsaved) { return null; }
    }
    function applyRecordedStyle(attributes, values, names) {
        for (var i = 0; i < names.length; i++) {
            var name = names[i];
            if (typeof values[name] === 'undefined') continue;
            var value = values[name];
            if (typeof value === 'object' && value.enumeration) {
                var type = enumerationType(name), symbol = value.enumeration.split('.');
                if (!type || symbol.length !== 2 || !/^[A-Z0-9_]+$/.test(symbol[1]) ||
                    String(type[symbol[1]]) !== value.enumeration) fail('转曲记录的排版样式无效。');
                attributes[name] = type[symbol[1]];
            } else attributes[name] = value;
        }
    }
    function validRecordedFrame(record) {
        if (!record || typeof record.text !== 'string' || !record.text.length || record.text.length > 24000 ||
            typeof record.name !== 'string' || typeof record.note !== 'string' ||
            !(record.runs instanceof Array) || !record.runs.length || !(record.paragraphs instanceof Array))
            return false;
        function point(value) {
            return value instanceof Array && value.length === 2 &&
                typeof value[0] === 'number' && isFinite(value[0]) &&
                typeof value[1] === 'number' && isFinite(value[1]);
        }
        if (record.kind === 'point') {
            if (!point(record.anchor)) return false;
        } else {
            if (record.kind !== 'area' || !(record.textPath instanceof Array) || record.textPath.length < 3 ||
                record.textPath.length > 10000) return false;
            for (var p = 0; p < record.textPath.length; p++) {
                var pathPoint = record.textPath[p];
                if (!(pathPoint instanceof Array) || pathPoint.length !== 3 ||
                    !point(pathPoint[0]) || !point(pathPoint[1]) || !point(pathPoint[2])) return false;
            }
        }
        var next = 0;
        for (var i = 0; i < record.runs.length; i++) {
            var run = record.runs[i], style = run && run.style;
            if (!style || typeof style.font !== 'string' || !style.font || !style.fill || !style.stroke ||
                run.start !== next || typeof run.length !== 'number' ||
                run.length < 1 || Math.floor(run.length) !== run.length)
                return false;
            next += run.length;
            if (next > record.text.length) return false;
        }
        for (i = 0; i < record.paragraphs.length; i++) {
            var paragraph = record.paragraphs[i];
            if (!paragraph || typeof paragraph.start !== 'number' || paragraph.start < 0 ||
                Math.floor(paragraph.start) !== paragraph.start || !paragraph.values)
                return false;
        }
        return true;
    }
    function commitRecorded(state) {
        if (!state.recordedShapes || !request.frames || request.frames.length !== state.recordedShapes.length)
            fail('转曲记录不完整。');
        var resolved = resolveRestoreTargets(state.recordedTargets,state.recordedShapes,true);
        var sources = resolved.items, selected = selectedIds(state.doc), fonts = {}, i, j, k;
        for (i = 0; i < sources.length; i++) {
            if (!sources[i]) continue;
            var record = request.frames[i];
            if (!validRecordedFrame(record)) return {ok:true,restored:false,reason:'invalid_record'};
            for (j = 0; j < record.runs.length; j++) {
                var name = record.runs[j].style.font, fontKey = '_' + name;
                if (!fonts[fontKey]) {
                    try { fonts[fontKey] = app.textFonts.getByName(name); }
                    catch (missingFont) { return {ok:true,restored:false,reason:'font_unavailable'}; }
                }
            }
        }
        var created = [], backups = [], reselect = [], replacing = false;
        try {
            for (i = 0; i < sources.length; i++) {
                live();
                if (!sources[i]) continue;
                var source = sources[i].item;
                record = request.frames[i];
                var tf;
                if (record.kind === 'area') {
                    var path = source.layer.pathItems.add(), anchors = [];
                    for (j = 0; j < record.textPath.length; j++) anchors.push(record.textPath[j][0]);
                    path.setEntirePath(anchors);
                    path.closed = true;
                    path.filled = path.stroked = false;
                    for (j = 0; j < record.textPath.length; j++) {
                        path.pathPoints[j].leftDirection = record.textPath[j][1];
                        path.pathPoints[j].rightDirection = record.textPath[j][2];
                    }
                    try { tf = source.layer.textFrames.areaText(path); }
                    catch (areaError) { path.remove(); throw areaError; }
                } else tf = source.layer.textFrames.pointText(record.anchor);
                created.push(tf);
                if (selected[state.recordedShapes[i].uuid]) reselect.push(tf);
                tf.move(source,ElementPlacement.PLACEBEFORE);
                tf.contents = record.text;
                tf.name = record.name;
                tf.note = record.note;
                for (j = 0; j < record.runs.length; j++) {
                    var run = record.runs[j], style = run.style;
                    for (k = run.start; k < run.start+run.length; k++) {
                        if (k % 64 === 0) live();
                        var attributes = tf.textRange.characters[k].characterAttributes;
                        attributes.textFont = fonts['_' + style.font];
                        applyRecordedStyle(attributes,style,recordCharacterNames);
                        attributes.fillColor = style.fill.kind === 'none' ? new NoColor() : makeColor(style.fill);
                        attributes.strokeColor = style.stroke.kind === 'none' ? new NoColor() : makeColor(style.stroke);
                        if (typeof style.manualKerning === 'number')
                            tf.textRange.characters[k].kerning = style.manualKerning;
                    }
                }
                for (j = 0; j < record.paragraphs.length; j++) {
                    var paragraph = record.paragraphs[j];
                    if (paragraph.start < tf.textRange.characters.length)
                        applyRecordedStyle(tf.textRange.characters[paragraph.start].paragraphAttributes,
                            paragraph.values,recordParagraphNames);
                }
                var before = state.references[i].bounds, current = source.visibleBounds;
                var sx = (current[2]-current[0])/(before[2]-before[0]);
                var sy = (current[1]-current[3])/(before[1]-before[3]);
                if (!isFinite(sx) || !isFinite(sy) || sx <= 0 || sy <= 0) fail('转曲记录位置无效。');
                if (Math.abs(sx-1) > 0.00001 || Math.abs(sy-1) > 0.00001)
                    tf.resize(sx*100,sy*100,true,true,true,true,100,Transformation.TOPLEFT);
                var ink = textInkBounds(tf);
                tf.translate(current[0]-ink[0],current[1]-ink[1]);
            }
            for (i = 0; i < sources.length; i++) if (sources[i]) {
                var original = sources[i].item;
                var copy = original.duplicate(original,ElementPlacement.PLACEAFTER);
                copy.hidden = true;
                backups.push({copy:copy,original:original});
            }
            live();
            replacing = true;
            for (i = 0; i < backups.length; i++) backups[i].original.remove();
            for (i = 0; i < backups.length; i++) backups[i].copy.remove();
            selectReplacements(reselect);
            delete sessions[request.token];
            return {ok:true,restored:true,count:created.length,skipped:resolved.skipped};
        } catch (error) {
            for (i = 0; i < created.length; i++) try { created[i].remove(); } catch (ignored) {}
            for (i = 0; i < backups.length; i++) {
                try { if (backups[i].original.parent) backups[i].copy.remove(); }
                catch (ignored) { try { backups[i].copy.hidden = false; } catch (ignore) {} }
            }
            if (request.fromDocument && !replacing) {
                live();
                return {ok:true,restored:false,reason:'invalid_record'};
            }
            throw error;
        }
    }
    var sessions = $.global.__textToolsEditSessions;
    if (!sessions) sessions = $.global.__textToolsEditSessions = {};
    try {
        if (action === 'discardEdit') { delete sessions[request.token]; return json({ok:true}); }
        live();
        if (!app.documents.length) fail('请先打开 Illustrator 文档。');
        var doc = app.activeDocument;
        if (action === 'prepareOutlineRecord') return json(prepareRecord(doc));
        if (action === 'outlineWithRecord') return json(createRecordedOutlines(doc));
        if (action === 'embedLegacyHistory') return json(embedLegacyHistory(doc));
        if (action === 'nativeOutline') { app.executeMenuCommand('outline'); return json({ok:true}); }
        if (action === 'mergeText') {
            var coordinates = app.coordinateSystem;
            if (coordinates === CoordinateSystem.DOCUMENTCOORDINATESYSTEM) return json(merge(doc));
            try {
                app.coordinateSystem = CoordinateSystem.DOCUMENTCOORDINATESYSTEM;
                return json(merge(doc));
            } finally { app.coordinateSystem = coordinates; }
        }
        if (action === 'captureRecorded' || action === 'captureOutlines' ||
            action === 'commitRecorded' || action === 'commitOutlines') {
            var previousCoordinates = app.coordinateSystem;
            try {
                app.coordinateSystem = CoordinateSystem.DOCUMENTCOORDINATESYSTEM;
                if (action === 'captureRecorded') return json(captureRecorded(doc));
                if (action === 'captureOutlines')
                    return json(request.token ? capture(restoreState(),false) : capture(newRestore(doc),true));
                var state = restoreState();
                // Illustrator groups all edits for Undo in the active document.
                // Restore the working tab before returning control to the user.
                if (state.doc !== doc) state.doc.activate();
                try {
                    return json(action === 'commitRecorded' ? commitRecorded(state) : commit(state));
                } finally {
                    if (app.activeDocument !== doc) doc.activate();
                }
            } finally { app.coordinateSystem = previousCoordinates; }
        }
        fail('未知文字编辑操作。');
    } catch (error) { return json({ok:false, message:String(error.message || error), line:Number(error.line)||0}); }
}
