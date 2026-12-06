"""Local JSON-lines OCR worker. No text or image leaves this computer."""
import contextlib
import json
import math
import os
import pathlib
import sys

engine = None

def column_gutters(rows):
    """A repeated vertical whitespace interval separates adjacent columns."""
    gaps=[]
    for row in rows:
        ordered=sorted(row,key=lambda p:p['x'])
        for left,right in zip(ordered,ordered[1:]):
            unit=min(left['height'],right['height'])
            start=left['x']+left['width']
            end=right['x']
            if end-start>=max(4,unit*0.18) and min(left['width'],right['width'])>=unit*1.5:
                gaps.append((start,end,min(left['y'],right['y']),unit))
    gutters=[]
    for start,end,y,unit in gaps:
        for other_start,other_end,other_y,other_unit in gaps:
            a=max(start,other_start);b=min(end,other_end)
            if b-a>=2 and abs(y-other_y)>min(unit,other_unit)*0.6:
                gutters.append((a,b))
                break
    return gutters

def assign_paragraphs(lines):
    """Join close, aligned rows; whitespace, size changes and columns split blocks."""
    blocks=[]
    for line in sorted(lines,key=lambda p:(p['y'],p['x'])):
        candidates=[]
        for block in blocks:
            previous=block[-1]
            unit=min(previous['height'],line['height'])
            gap=line['y']-(previous['y']+previous['height'])
            ratio=max(previous['height'],line['height'])/max(1,unit)
            overlap=min(previous['x']+previous['width'],line['x']+line['width'])-max(previous['x'],line['x'])
            aligned=abs(previous['x']-line['x'])<=max(4,unit*2.8)
            same_column=overlap>=min(previous['width'],line['width'])*0.5
            distinct_row=line['y']+line['height']/2 > previous['y']+previous['height']/2+unit*0.35
            if -unit*0.6<=gap<=max(4,unit*0.9) and ratio<=1.65 and aligned and same_column and distinct_row:
                candidates.append((max(0,gap),abs(previous['x']-line['x']),block))
        if candidates:
            min(candidates,key=lambda item:item[:2])[2].append(line)
        else:
            blocks.append([line])
    blocks.sort(key=lambda b:(b[0]['y'],b[0]['x']))
    ordered=[]
    for index,block in enumerate(blocks):
        for line in block:
            ordered.append(dict(line,paragraph=index))
    return ordered

def assign_small_groups(lines):
    """Keep each selectable group to one line or a close two-line continuation."""
    ordered=[]
    group=-1
    count=0
    previous=None
    for line in lines:
        join=False
        if previous and count==1 and previous['paragraph']==line['paragraph']:
            unit=min(previous['height'],line['height'])
            gap=line['y']-previous['y']-previous['height']
            ratio=max(previous['height'],line['height'])/max(1,unit)
            aligned=abs(previous['x']-line['x'])<=max(3,unit*0.8)
            continuation=previous['text'].rstrip().upper().endswith((' OF',' AND',' &','-'))
            # A line with a sentence-ending mark is already independent.
            ended=previous['text'].rstrip().endswith(('.', '!', '?', '。', '！', '？', ';', '；'))
            join=(-unit*0.6<=gap<=max(2,unit*0.15) and ratio<=1.25
                  and (aligned or continuation) and not ended)
        if not join:
            group+=1
            count=0
        count+=1
        ordered.append(dict(line,group=group))
        previous=line
    return ordered

def reading_angle(result):
    """Recover page orientation without merging upright crops by screen rows.

    RapidOCR turns tall detection crops and classifies 180-degree text before
    recognition, while its returned boxes remain in the original image space.
    Use the same crop/classifier on a bounded sample to orient layout geometry.
    """
    if result.txts is None or result.img is None:
        return 0.0
    samples=[]
    for index,(box,text) in enumerate(zip(result.boxes,result.txts)):
        horizontal=(math.dist(box[0],box[1])+math.dist(box[3],box[2]))/2
        vertical=(math.dist(box[0],box[3])+math.dist(box[1],box[2]))/2
        if min(horizontal,vertical)<=0 or not all(math.isfinite(float(v)) for point in box for v in point):
            raise ValueError('识别结果包含无效位置，请重新提取。')
        if max(horizontal,vertical)/min(horizontal,vertical)>=2 and len(str(text).strip())>=3:
            direction=box[3]-box[0] if vertical>=horizontal*1.5 else box[1]-box[0]
            samples.append((index,math.atan2(float(direction[1]),float(direction[0])),min(40,len(str(text).strip()))))
    samples=sorted(samples,key=lambda v:-v[2])[:16]
    if not samples:
        return 0.0
    crops=engine.crop_text_regions(result.img,result.boxes[[v[0] for v in samples]])
    classified=engine.text_cls(crops).cls_res
    if not classified or len(classified)!=len(samples):
        return 0.0
    dx=dy=weight=0.0
    for (_,angle,length),(label,score) in zip(samples,classified):
        if '180' in str(label) and float(score)>engine.text_cls.cls_thresh:
            angle+=math.pi
        unit=length*float(score)
        dx+=math.cos(angle)*unit;dy+=math.sin(angle)*unit;weight+=unit
    if weight<=0 or math.hypot(dx,dy)<weight*0.75:
        return 0.0
    angle=math.atan2(dy,dx)
    return angle if abs(angle)>math.radians(2) else 0.0

def get_engine():
    global engine
    if engine is None:
        from rapidocr import RapidOCR
        package = pathlib.Path(__import__('rapidocr').__file__).parent
        models = package / 'models'
        # Pin bundled models explicitly: no runtime download or silent update.
        files = list(models.glob('*.onnx'))
        def pick(kind):
            found = [p for p in files if kind in p.name.lower()]
            if len(found) != 1:
                raise ValueError(f'离线 OCR {kind} 模型不完整，请重新解压完整插件。')
            return str(found[0])
        engine = RapidOCR(params={
            'Global.text_score': 0.35,
            'Global.max_side_len': 8192,
            'Global.log_level': 'error',
            'EngineConfig.onnxruntime.intra_op_num_threads': max(1,min(4,(os.cpu_count() or 2)//2)),
            'EngineConfig.onnxruntime.inter_op_num_threads': 1,
            'Det.model_path': pick('det'),
            'Cls.model_path': pick('cls'),
            'Rec.model_path': pick('rec'),
        })
    return engine


def recognize_outline_line(path):
    # Outline geometry supplies the crop. Reading the whole line keeps
    # neighboring letters and punctuation in the recognizer's context.
    from rapidocr.ch_ppocr_rec import TextRecInput
    local_engine = get_engine()
    result = local_engine.text_rec(TextRecInput(img=local_engine.load_img(path)))
    if not result.txts:
        return {'ok': True, 'text': '', 'score': 0.0}
    return {'ok': True, 'text': str(result.txts[0]).strip(), 'score': float(result.scores[0])}


def recognize(path):
    from PIL import Image
    with Image.open(path) as image:
        width, height = image.size
        if width * height > 32_000_000:
            raise ValueError('图片过大，请缩小或分区域提取。')
    result = get_engine()(path)
    if result.txts is not None and len(result.txts)>2500:
        raise ValueError('识别文字过多，请分区域提取。')
    angle=reading_angle(result)
    cosine,sine=math.cos(angle),math.sin(angle)
    lines=[]
    if result.txts is not None:
        for box, text, score in zip(result.boxes, result.txts, result.scores):
            text=str(text).strip()
            if not text:
                continue
            xs=[float(point[0])*cosine+float(point[1])*sine for point in box]
            ys=[-float(point[0])*sine+float(point[1])*cosine for point in box]
            # The vertical sides measure the glyph height. An axis-aligned
            # box includes the line's tilt and can inflate both size and gaps.
            horizontal=(math.dist(box[0],box[1])+math.dist(box[3],box[2]))/2
            vertical=(math.dist(box[0],box[3])+math.dist(box[1],box[2]))/2
            glyph_height=max(1,horizontal if vertical>=horizontal*1.5 else vertical)
            direction=box[3]-box[0] if vertical>=horizontal*1.5 else box[1]-box[0]
            line_angle=math.atan2(float(direction[1]),float(direction[0]))
            if not all(math.isfinite(value) for value in xs+ys+[glyph_height,float(score)]):
                raise ValueError('识别结果包含无效位置，请重新提取。')
            lines.append({'text':text,'score':float(score),'x':min(xs),
                          'y':(min(ys)+max(ys)-glyph_height)/2,
                          'height':glyph_height,'width':max(xs)-min(xs),
                          '_merge':abs(math.sin(line_angle-angle))<0.35})
    # Order rows from top to bottom. Join nearby fragments on the same visual
    # line, but leave separate columns and every distinct line independent.
    rows=[]
    for line in sorted(lines,key=lambda p:(p['y'],p['x'])):
        reference=rows[-1][0] if rows else None
        unit=min(line['height'],reference['height']) if reference else 1
        same_row=reference and reference['_merge'] and line['_merge'] and abs(line['y']+line['height']/2-reference['y']-reference['height']/2)<=max(3,unit*0.35)
        if same_row and max(line['height'],reference['height'])/unit<=1.65:
            rows[-1].append(line)
        else:
            rows.append([line])
    ordered=[]
    gutters=column_gutters(rows)
    for row in rows:
        merged=[]
        for line in sorted(row,key=lambda p:p['x']):
            previous=merged[-1] if merged else None
            gap=line['x']-(previous['x']+previous['width']) if previous else float('inf')
            column_break=previous and any(previous['x']+previous['width']<=a and line['x']>=b for a,b in gutters)
            unit=min(previous['height'],line['height']) if previous else 1
            if previous and not column_break and -unit*0.15<=gap<=max(3,unit*0.35):
                latin=(previous['text'][-1].isascii() and previous['text'][-1].isalnum()
                       and line['text'][0].isascii() and line['text'][0].isalnum())
                previous['text']+=(' ' if latin else '')+line['text']
                right=max(previous['x']+previous['width'],line['x']+line['width'])
                center=(previous['y']+previous['height']/2+line['y']+line['height']/2)/2
                previous['height']=max(previous['height'],line['height'])
                previous['y']=center-previous['height']/2
                previous['width']=right-previous['x']
                previous['score']=min(previous['score'],line['score'])
            else:
                merged.append(dict(line))
        ordered.extend(merged)
    ordered=assign_small_groups(assign_paragraphs(ordered))
    for line in ordered:
        line.pop('_merge',None)
    return {'ok':True,'lines':ordered,'paragraphs':len({p['paragraph'] for p in ordered}),
            'groups':len({p['group'] for p in ordered}),'width':width,'height':height,
            'reading_angle_degrees':round(math.degrees(angle),2)}

def main():
    for raw in sys.stdin:
        try:
            request=json.loads(raw)
            with contextlib.redirect_stdout(sys.stderr):
                if request['command']=='ocr':
                    response=recognize(request['path'])
                elif request['command']=='outlineLine':
                    response=recognize_outline_line(request['path'])
                elif request['command']=='ping':
                    response={'ok':True}
                elif request['command']=='shutdown':
                    return
                else:
                    raise ValueError('未知 OCR 操作。')
        except Exception as error:
            response={'ok':False,'message':str(error)}
        print(json.dumps(response,ensure_ascii=True),flush=True)

if __name__=='__main__':
    main()
