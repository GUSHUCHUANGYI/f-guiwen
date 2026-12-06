/* Illustrator 24.0+ / ExtendScript. Each commit is one native undo operation. */
function TextToolsDispatch(action, p) {
    function encode(v) {
        if (v === null || typeof v === 'undefined') return 'null';
        if (typeof v === 'string') return '"' + v.replace(/\\/g, '\\\\').replace(/"/g, '\\"').replace(/\r/g, '\\r').replace(/\n/g, '\\n').replace(/\t/g, '\\t').replace(/[\x00-\x1f]/g, function(c){return '\\u' + ('0000'+c.charCodeAt(0).toString(16)).slice(-4);}) + '"';
        if (typeof v === 'number' || typeof v === 'boolean') return String(v);
        var out = [], i;
        if (v instanceof Array) { for(i=0;i<v.length;i++)out.push(encode(v[i])); return '['+out.join(',')+']'; }
        for(i in v)if(v.hasOwnProperty(i))out.push(encode(i)+':'+encode(v[i]));
        return '{'+out.join(',')+'}';
    }
    function fail(message) { throw new Error(message); }
    function uuidOf(o) {
        var id=String(o.uuid);
        if(!id || id==='undefined' || id==='null')fail('该 Illustrator 对象缺少安全标识，已停止操作；请更新 Illustrator。');
        return id;
    }
    function frameOf(r) {
        var f = r;
        for(var i=0;i<12 && f;i++,f=f.parent) {
            if(f.typename==='TextFrame')return f;
            if(f.typename==='Story' && f.textFrames.length) {
                for(var j=0;j<f.textFrames.length;j++) {
                    var frame=f.textFrames[j];
                    if(r.start>=frame.textRange.start && r.start<=frame.textRange.end)return frame;
                }
            }
        }
        fail('无法定位选中的文字框。');
    }
    function selectionKey(d) {
        var s=d.selection, a=[];
        function one(o) {
            if(o.typename==='TextRange')a.push('range:'+frameOf(o).uuid+':'+o.start+':'+o.end);
            else if(o.typename==='TextFrame' && o.textSelection && o.textSelection.length) {
                for(var j=0;j<o.textSelection.length;j++)a.push('frame-range:'+o.uuid+':'+o.textSelection[j].start+':'+o.textSelection[j].end);
            }
            else a.push(o.typename+':'+o.uuid);
        }
        if(s && s.typename==='TextRange')one(s);
        else if(s && s.length)for(var i=0;i<s.length;i++)one(s[i]);
        a.sort(); return a.join('|');
    }
    function rectSame(a,b) {for(var i=0;i<4;i++)if(Math.abs(a[i]-b[i])>0.01)return false;return true;}
    function live(s) {
        var path=s && s.cancelPath || p.cancelPath;
        if(path && new File(path).exists)fail('任务已结束，已取消写入。');
    }
    function ordered(list, objectOf) {
        var decorated=[];
        for(var n=0;n<list.length;n++)decorated.push({value:list[n],bounds:objectOf(list[n]).visibleBounds.slice(0),index:n});
        // Quantized row keys make the comparison transitive and deterministic.
        decorated.sort(function(a,b){return Math.round(b.bounds[1]/4)-Math.round(a.bounds[1]/4) || a.bounds[0]-b.bounds[0] || a.index-b.index;});
        for(n=0;n<list.length;n++)list[n]=decorated[n].value;
        return list;
    }
    // A nonzero strokeWeight written after NoColor can paint a black stroke
    // even while Illustrator's getter still reports NoColor. Restore color last.
    var styleNames=['size','textFont','fillColor','strokeWeight','strokeColor','leading','autoLeading','tracking','horizontalScale','verticalScale','baselineShift','underline','strikeThrough'];
    function styles(frame) {
        var result=[],chars=frame.textRange.characters;
        for(var i=0;i<chars.length;i++) {
            if(i%32===0)live(null);
            var ca=chars[i].characterAttributes, values={};
            for(var j=0;j<styleNames.length;j++)try{values[styleNames[j]]=ca[styleNames[j]];}catch(ignored){}
            result.push(values);
        }
        return result;
    }
    function applyStyle(character, values) {
        for(var j=0;j<styleNames.length;j++) {
            var name=styleNames[j];if(typeof values[name]!=='undefined')try{character.characterAttributes[name]=values[name];}catch(ignored){}
        }
    }
    function restoreStyles(frame, values) {
        var chars=frame.textRange.characters;
        for(var i=0;i<chars.length && i<values.length;i++)applyStyle(chars[i],values[i]);
    }
    function resolveItem(d,id,kind) {
        // Fresh collection lookup is reliable across creation and undo. Some
        // host builds return an invalid native proxy from getPageItemFromUuid.
        var items=kind==='TextFrame'?d.textFrames:d.pageItems;
        for(var j=0;j<items.length;j++){if(j%64===0)live(null);if(String(items[j].uuid)===id)return items[j];}
        return null;
    }
    function usable(o) {
        for(var i=0;i<20 && o && o.typename!=='Document';i++,o=o.parent) {
            if(o.locked || o.hidden || o.typename==='Layer' && !o.visible)fail('选中对象所在图层已锁定或隐藏。');
            if(typeof o.opacity==='number' && o.opacity<=0)fail('选中对象不可见，请选择可见的对象。');
        }
    }
    function collectText(o, list, owner) {
        if(o.typename==='TextRange') {
            if(!o.contents || !String(o.contents).replace(/\s/g,''))fail('请选中需要翻译的文字，不能只放置文字光标。');
            var f=owner || frameOf(o); usable(f);
            list.push({frame:f,start:o.start,end:o.end,whole:false,text:String(o.contents),original:String(f.contents)});
        } else if(o.typename==='TextFrame') {
            // In Illustrator 2024 the document selection remains [TextFrame]
            // after highlighting characters. The exact highlight lives here.
            var ranges=o.textSelection;
            if(ranges && ranges.length) {
                for(var j=0;j<ranges.length;j++) {
                    if(String(ranges[j].contents)!==String(o.contents)) {
                        collectText(ranges[j],list,o);
                        return;
                    }
                }
            }
            if(!String(o.contents).replace(/\s/g,''))fail('选中的文字框为空。');
            usable(o);list.push({frame:o,whole:true,text:String(o.contents),original:String(o.contents)});
        } else if(o.typename==='GroupItem') {
            for(var i=0;i<o.pageItems.length;i++)if(o.pageItems[i].parent===o)collectText(o.pageItems[i],list);
        }
    }
    function createSession(d) {
        var id=String(new Date().getTime())+'-'+String(Math.random()).slice(2), key;
        for(key in sessions)if(new Date().getTime()-sessions[key].created>600000)delete sessions[key];
        var s={doc:d,key:selectionKey(d),created:new Date().getTime(),cancelPath:p.cancelPath}; sessions[id]=s;
        return {id:id,state:s};
    }
    function getSession(id, background) {
        var s=sessions[id];if(!s)fail('操作已过期，请重新选择后点击。');
        live(s);
        var open=false;for(var i=0;i<app.documents.length;i++)if(app.documents[i]===s.doc)open=true;
        if(!open)fail('原文档已关闭，已取消写入。');
        if(!background && app.activeDocument!==s.doc)fail('当前文档已改变，请回到原文档重新操作。');
        if(!background && selectionKey(s.doc)!==s.key)fail('选区已改变，已取消写入。请重新选择后点击。');
        return s;
    }
    function imageIn(o) {
        if(o.typename==='RasterItem' || o.typename==='PlacedItem')return true;
        if(o.typename==='GroupItem' && o.clipped) {
            var count=0;
            for(var i=0;i<o.pageItems.length;i++)if(o.pageItems[i].parent===o && imageIn(o.pageItems[i]))count++;
            return count===1;
        }
        return false;
    }
    function imageBounds(o) {
        var bounds=ownImageBounds(o), parent=o.parent;
        for(var n=0;n<20 && parent && parent.typename!=='Document';n++,parent=parent.parent) {
            if(parent.typename==='GroupItem' && parent.clipped) {
                var clip=ownImageBounds(parent);
                bounds=[Math.max(bounds[0],clip[0]),Math.min(bounds[1],clip[1]),Math.min(bounds[2],clip[2]),Math.max(bounds[3],clip[3])];
            }
        }
        return bounds;
    }
    function ownImageBounds(o) {
        if(o.typename==='GroupItem' && o.clipped) {
            for(var i=0;i<o.pageItems.length;i++) {
                var c=o.pageItems[i];
                if(c.typename==='PathItem' && c.clipping)return c.geometricBounds.slice(0);
                if(c.typename==='CompoundPathItem' && c.pathItems.length && c.pathItems[0].clipping)return c.geometricBounds.slice(0);
            }
        }
        return o.visibleBounds.slice(0);
    }
    function imageVersion(item) {
        var out=[];
        function clipShape(groupItem) {
            var paths=groupItem.pathItems;
            for(var pathIndex=0;pathIndex<paths.length;pathIndex++) {
                var path=paths[pathIndex];if(!path.clipping)continue;
                out.push('ancestor-mask:'+path.uuid);
                var points=path.pathPoints;
                for(var pointIndex=0;pointIndex<points.length;pointIndex++) {
                    var point=points[pointIndex];out.push(point.anchor.join(',')+':'+point.leftDirection.join(',')+':'+point.rightDirection.join(','));
                }
            }
            var compounds=groupItem.compoundPathItems;
            for(var compoundIndex=0;compoundIndex<compounds.length;compoundIndex++) {
                var compound=compounds[compoundIndex];
                if(compound.pathItems.length && compound.pathItems[0].clipping)visit(compound);
            }
        }
        function visit(o) {
            out.push(o.typename+':'+o.uuid+':'+o.opacity+':'+o.visibleBounds.join(','));
            if(o.typename==='PlacedItem')try{var f=o.file;out.push(f.fsName+':'+f.length+':'+f.modified.getTime());}catch(ignored){}
            if(o.typename==='RasterItem' || o.typename==='PlacedItem')try{
                var m=o.matrix;out.push([m.mValueA,m.mValueB,m.mValueC,m.mValueD,m.mValueTX,m.mValueTY].join(','));
            }catch(ignored){}
            if(o.typename==='PathItem' && o.clipping)for(var i=0;i<o.pathPoints.length;i++) {
                var q=o.pathPoints[i];out.push(q.anchor.join(',')+':'+q.leftDirection.join(',')+':'+q.rightDirection.join(','));
            }
            if(o.typename==='GroupItem')for(var j=0;j<o.pageItems.length;j++)if(o.pageItems[j].parent===o)visit(o.pageItems[j]);
            if(o.typename==='CompoundPathItem')for(var k=0;k<o.pathItems.length;k++)visit(o.pathItems[k]);
        }
        visit(item);
        var parent=item.parent;for(var n=0;n<20 && parent && parent.typename!=='Document';n++,parent=parent.parent) {
            out.push('ancestor:'+parent.typename+':'+parent.opacity);
            if(parent.typename==='GroupItem' && parent.clipped)clipShape(parent);
        }
        return out.join('|');
    }
    function captureImages(d) {
        var selected=d.selection,list=[];
        if(!selected || selected.typename==='TextRange' || !selected.length || selected.length>7)fail('每次请选择 1 至 7 张图片，再点击「提取文字」。');
        for(var i=0;i<selected.length;i++) {
            if(!imageIn(selected[i]))fail('提取文字只能选择图片或含一张图片的剪切组。');
            usable(selected[i]);var bounds=imageBounds(selected[i]);
            if(bounds[2]-bounds[0]<0.1 || bounds[1]-bounds[3]<0.1)fail('选中图片没有可识别的可见区域。');
            list.push({item:selected[i],bounds:bounds,version:imageVersion(selected[i])});
        }
        ordered(list,function(v){return v.item;});
        for(i=0;i<list.length;i++) {
            list[i].uuid=uuidOf(list[i].item);delete list[i].item;
        }
        var session=createSession(d);session.state.images=list;
        return session;
    }
    function imageRecord(s,index) {
        var r=s.images[typeof index==='number'?index:0];if(!r)fail('图片序号无效。');
        var item=resolveItem(s.doc,r.uuid);
        if(!item)fail('原图片已删除或撤销，已取消该任务写入。');
        usable(item);
        if(!rectSame(imageBounds(item),r.bounds) || imageVersion(item)!==r.version)fail('原图片或剪切范围已改变，已取消该任务写入。');
        return {item:item,bounds:r.bounds};
    }
    function intersects(a,b,gap) {return a[0]<b[2]+gap && a[2]>b[0]-gap && a[1]>b[3]-gap && a[3]<b[1]+gap;}
    function union(a,b) {return a?[Math.min(a[0],b[0]),Math.max(a[1],b[1]),Math.max(a[2],b[2]),Math.min(a[3],b[3])]:b.slice(0);}
    function outputPosition(d,bounds,width,height,newGroups) {
        var obstacles=[],i,j;
        for(i=0;i<d.pageItems.length;i++) {
            if(i%64===0)live(null);
            var item=d.pageItems[i];if(item.parent.typename!=='Layer' || item.hidden || !item.layer.visible)continue;
            var ours=false;for(j=0;j<newGroups.length;j++)if(item===newGroups[j])ours=true;
            if(!ours)try{obstacles.push(item.visibleBounds.slice(0));}catch(ignored){}
        }
        var board=null,best=0;
        for(i=0;i<d.artboards.length;i++) {
            var ab=d.artboards[i].artboardRect,area=Math.max(0,Math.min(ab[2],bounds[2])-Math.max(ab[0],bounds[0]))*Math.max(0,Math.min(ab[1],bounds[1])-Math.max(ab[3],bounds[3]));
            if(area>best){best=area;board=ab;}
        }
        var gap=Math.max(24,(bounds[2]-bounds[0])*0.06);
        function search(right,inside,offset) {
            var x=right?bounds[2]+gap:bounds[0]+(offset || 0),y=right?bounds[1]:bounds[3]-gap;
            for(var attempt=0;attempt<obstacles.length+2;attempt++) {
                var rect=[x,y,x+width,y-height];
                if(inside && board && (rect[0]<board[0] || rect[2]>board[2] || rect[1]>board[1] || rect[3]<board[3]))return null;
                var hit=null;for(var k=0;k<obstacles.length;k++)if(intersects(rect,obstacles[k],12)){hit=obstacles[k];break;}
                if(!hit)return [x,y];
                if(right)x=Math.max(x+gap,hit[2]+gap);else y=Math.min(y-gap,hit[3]-gap);
            }
            return null;
        }
        function nearby(inside) {
            var shift=width+gap;
            var positions=[search(true,inside),search(false,inside,0),search(false,inside,shift),search(false,inside,-shift),search(false,inside,2*shift),search(false,inside,-2*shift)];
            var cx=(bounds[0]+bounds[2])/2,cy=(bounds[1]+bounds[3])/2;
            var nearest=null,score=Number.MAX_VALUE;
            for(var k=0;k<positions.length;k++)if(positions[k]) {
                var pos=positions[k],dx=pos[0]+width/2-cx,dy=pos[1]-height/2-cy;
                var distance=(dx*dx+dy*dy)*(k===0?0.95:1);
                if(distance<score){score=distance;nearest=pos;}
            }
            // Prefer the right when similarly close, but do not jump across
            // distant artwork while a nearby space below is available.
            return nearest;
        }
        return nearby(true) || nearby(false);
    }
    var sessions=$.global.__textToolsSessions;
    if(!sessions)sessions=$.global.__textToolsSessions={};
    try {
        if(action==='discard') {delete sessions[p.token];return encode({ok:true});}
        live(null);
        if(!isFinite(parseFloat(app.version)) || parseFloat(app.version)<24)fail('该版本缺少安全对象标识，需要 Illustrator 2020（24.0）或更新版本。');
        if(action==='checkHost')return encode({ok:true,version:String(app.version),documents:app.documents.length});
        if(app.documents.length===0)fail('请先打开 Illustrator 文档。');
        var d=app.activeDocument, s, selected, i;
        if(action==='locateOutput') {
            var last=$.global.__textToolsLastOutput,found=[],total=null;
            if(!last || !last.ids)fail('还没有可定位的提取结果。');
            if(last.doc!==d)fail('请回到生成结果的文档，再点击「定位结果」。');
            var ids={};for(i=0;i<last.ids.length;i++)ids['_'+last.ids[i]]=true;
            // Undo invalidates native object references. Resolve only groups
            // that still exist in the document instead of touching old handles.
            for(i=0;i<d.groupItems.length;i++)try {
                var g=d.groupItems[i];if(!ids['_'+g.uuid])continue;
                var b=g.visibleBounds;
                if(g.parent && !g.hidden && g.layer.visible){found.push(g);total=union(total,b);}
            }catch(ignored){}
            if(!found.length)fail('上次提取结果已删除、撤销或隐藏，请重新提取。');
            var view=d.views[0],viewport=view.bounds;
            var screenWidth=Math.abs(viewport[2]-viewport[0])*view.zoom;
            var screenHeight=Math.abs(viewport[1]-viewport[3])*view.zoom;
            var zoom=Math.min(screenWidth/Math.max(1,total[2]-total[0]),screenHeight/Math.max(1,total[1]-total[3]))*0.8;
            view.zoom=Math.max(0.03125,Math.min(4,zoom));
            live(null);
            view.centerPoint=[(total[0]+total[2])/2,(total[1]+total[3])/2];
            d.selection=null;for(i=0;i<found.length;i++)try{found[i].selected=true;}catch(ignored){}
            app.redraw();return encode({ok:true,paragraphs:found.length,bounds:total});
        }
        if(action==='captureText') {
            var list=[];selected=d.selection;
            if(selected && selected.typename==='TextRange')collectText(selected,list);
            else if(selected && selected.length) {
                for(i=0;i<selected.length;i++) {
                    live(null);
                    if(selected[i].typename!=='TextFrame' && selected[i].typename!=='GroupItem')fail('翻译文字只能选择可编辑文字或文字组。');
                    collectText(selected[i],list);
                }
            }
            if(!list.length)fail('请先选中需要翻译的可编辑文字，再点击「翻译文字」。');
            ordered(list,function(v){return v.frame;});
            // A range in threaded area text can span several frames. Keep that
            // unsupported case unchanged rather than rewriting a whole story.
            for(i=0;i<list.length;i++) {
                live(null);
                uuidOf(list[i].frame);
                if(!list[i].whole && list[i].frame.story.textFrames.length>1)fail('串联文字框请直接选择单个文字框后翻译。');
                if(list[i].frame.story.textFrames.length>1)fail('串联文字框暂不支持原位翻译，请选择独立文字框。');
                if(list[i].original.length>24000)fail('选中文字过长，请分段翻译。');
                list[i].styles=styles(list[i].frame);
            }
            var texts=[];for(i=0;i<list.length;i++)texts.push(list[i].text);
            for(i=0;i<list.length;i++){list[i].uuid=uuidOf(list[i].frame);delete list[i].frame;}
            s=createSession(d);s.state.text=list;
            return encode({ok:true,token:s.id,texts:texts});
        }
        if(action==='commitText') {
            s=getSession(p.token);
            if(!p.texts || p.texts.length!==s.text.length)fail('翻译结果数量不匹配，原文未更改。');
            var current=[];
            for(i=0;i<s.text.length;i++) {
                live(s);
                var record=s.text[i],frame=resolveItem(s.doc,record.uuid,'TextFrame');
                if(!frame)fail('原文字已删除或撤销，已取消写入。');
                usable(frame);
                if(String(frame.contents)!==record.original)fail('原文已被编辑，已取消写入。');
                var copy={frame:frame};for(var key in record)if(record.hasOwnProperty(key))copy[key]=record[key];current.push(copy);
                if(!String(p.texts[i]).replace(/\s/g,''))fail('翻译结果为空，原文未更改。');
            }
            var applied=[];
            try {
                // Reverse order preserves offsets if several ranges share a frame.
                for(i=current.length-1;i>=0;i--) {
                    live(s);
                    var t=current[i], r=t.frame.textRange;
                    var offset=t.whole?0:t.start-r.start,oldLength=t.whole?t.original.length:t.end-t.start;
                    if(!t.whole){r.start=t.start;r.end=t.end;}
                    applied.push(t);
                    var replacement=String(p.texts[i]).replace(/\r\n|\n/g,'\r');r.contents=replacement;
                    var chars=t.frame.textRange.characters;
                    for(var c=0;c<replacement.length && offset+c<chars.length;c++) {
                        if(c%32===0)live(s);
                        var style=t.styles[offset+Math.min(oldLength-1,Math.floor(c*oldLength/Math.max(1,replacement.length)))];
                        if(style)applyStyle(chars[offset+c],style);
                    }
                }
                live(s);
            }catch(e) {
                for(i=0;i<applied.length;i++)try{applied[i].frame.contents=applied[i].original;restoreStyles(applied[i].frame,applied[i].styles);}catch(ignore){}
                throw e;
            }
            delete sessions[p.token];app.redraw();
            return encode({ok:true,count:p.texts.length});
        }
        if(action==='captureImages') {
            s=captureImages(d);return encode({ok:true,token:s.id,count:s.state.images.length});
        }
        if(action==='captureImage') {
            var id=p.token;
            if(!id){var initial=captureImages(d);id=initial.id;}
            s=getSession(id,true);
            var record=imageRecord(s,p.index),item=record.item,bounds=record.bounds,w=bounds[2]-bounds[0],h=bounds[1]-bounds[3];
            var interaction=app.userInteractionLevel;
            try {
                app.userInteractionLevel=UserInteractionLevel.DONTDISPLAYALERTS;
                // Always use the displayed artwork: clipping, transformation
                // and visible overlays must match what the user sees.
                if(w*h>32000000)fail('图片尺寸过大，请缩小后提取。');
                var opt=new ImageCaptureOptions();opt.transparency=false;opt.antiAliasing=true;opt.matte=true;
                var white=new RGBColor();white.red=white.green=white.blue=255;opt.matteColor=white;
                var scale=Math.min(4,2048/Math.max(w,h),Math.sqrt(4000000/(w*h)));
                opt.resolution=Math.max(72,Math.min(288,72*scale));
                s.doc.imageCapture(new File(p.path),bounds,opt);
                live(s);
            }finally {
                app.userInteractionLevel=interaction;
            }
            return encode({ok:true,token:id,bounds:bounds});
        }
        if(action==='commitImage') {
            s=getSession(p.token,true);
            var record=imageRecord(s,p.index),image=record.item,bounds=record.bounds;
            if(!p.lines || !p.lines.length)fail('没有识别到文字，图片保持不变。');
            if(p.lines.length>2500)fail('识别文字过多，请分区域提取。');
            if(!isFinite(p.height) || p.height<=0)fail('识别结果尺寸无效，已取消写入。');
            for(i=0;i<p.lines.length;i++)if(!isFinite(p.lines[i].height) || p.lines[i].height<=0 || typeof p.lines[i].text!=='string' || !p.lines[i].text.replace(/\s/g,''))fail('识别结果无效，已取消写入。');
            // One/two-line groups remain independently selectable on the layer.
            // Paragraphs are separated by a larger gap, without an outer wrapper.
            var parent=image.layer, groups=[], previousParagraph=null, previousSmallGroup=null, group=null;
            var x=0,y=0,font=null,total=null,previousSize=0,section=0,rows=[];
            var names=['MicrosoftYaHei','MicrosoftYaHeiUI','NotoSansCJKsc-Regular','ArialMT'];
            for(i=0;i<names.length && !font;i++)try{font=app.textFonts.getByName(names[i]);}catch(ignore){}
            try {
                for(i=0;i<p.lines.length;i++) {
                    live(s);
                    var line=p.lines[i], paragraph=typeof line.paragraph==='number' ? line.paragraph : i;
                    var smallGroup=typeof line.group==='number' ? line.group : i;
                    var size=Math.max(8,Math.min(60,Number(line.height)*(bounds[1]-bounds[3])/p.height*0.8));
                    var sectionBreak=group===null || paragraph!==previousParagraph;
                    var groupBreak=sectionBreak || smallGroup!==previousSmallGroup || group.textFrames.length>=2;
                    if(groupBreak) {
                        if(sectionBreak)section++;
                        group=parent.groupItems.add();groups.push(group);
                        group.opacity=0;
                        group.name='提取文字 · 第 '+section+' 段 · 第 '+groups.length+' 组';
                        previousParagraph=paragraph;previousSmallGroup=smallGroup;
                    }
                    var tf=group.textFrames.add();tf.contents=String(line.text).replace(/\r\n|\r|\n/g,' ');
                    tf.name='第 '+(i+1)+' 行';
                    tf.textRange.characterAttributes.size=size;
                    tf.textRange.paragraphAttributes.justification=Justification.LEFT;
                    tf.textRange.characterAttributes.tracking=0;
                    tf.textRange.characterAttributes.horizontalScale=100;
                    tf.textRange.characterAttributes.verticalScale=100;
                    if(font)tf.textRange.characterAttributes.textFont=font;
                    var black=new RGBColor();black.red=black.green=black.blue=0;
                    tf.textRange.characterAttributes.fillColor=black;
                    tf.textRange.characterAttributes.strokeColor=new NoColor();
                    rows.push({frame:tf,size:size,sectionBreak:sectionBreak,groupBreak:groupBreak});
                }
                // Finish styling before taking bounds snapshots. Keep the
                // provisional text transparent until its final position exists.
                // A redraw here would split Illustrator's native undo step.
                for(i=0;i<rows.length;i++) {
                    live(s);
                    var row=rows[i],tf=row.frame,b=tf.visibleBounds.slice(0);
                    if(i>0) {
                        var unit=Math.max(previousSize,row.size);
                        var spacing=row.sectionBreak?Math.max(24,unit*1.8):(row.groupBreak?Math.max(10,unit*0.65):Math.max(4,unit*0.35));
                        y-=spacing;
                    }
                    var rowTop=y,inkHeight=b[1]-b[3];
                    tf.translate(x-b[0],y-b[1]);
                    y=rowTop-inkHeight;previousSize=row.size;
                }
                for(i=0;i<groups.length;i++)total=union(total,groups[i].visibleBounds);
                var position=outputPosition(s.doc,bounds,total[2]-total[0],total[1]-total[3],groups);
                if(!position)fail('没有找到可放置文字的空白位置。');
                for(i=0;i<groups.length;i++){live(s);groups[i].translate(position[0]-total[0],position[1]-total[1]);}
                live(s);
                for(i=0;i<groups.length;i++)groups[i].opacity=100;
            }catch(e){for(i=0;i<groups.length;i++)try{groups[i].remove();}catch(ignored){}throw e;}
            if(!s.outputIds)s.outputIds=[];
            for(i=0;i<groups.length;i++)s.outputIds.push(String(groups[i].uuid));
            $.global.__textToolsLastOutput={doc:s.doc,ids:s.outputIds.slice(0)};
            app.redraw();
            return encode({ok:true,count:p.lines.length,paragraphs:groups.length,sections:section,position:position});
        }
        fail('未知操作。');
    }catch(error){return encode({ok:false,message:String(error.message || error),line:Number(error.line)||0});}
}
