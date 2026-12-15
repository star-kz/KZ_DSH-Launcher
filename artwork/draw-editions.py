"""Render the four original vector backdrops, including their night plates."""
from pathlib import Path
from math import sin, cos, pi
import fitz

OUT = Path(__file__).resolve().parents[1] / 'artwork'

def petals(night):
    base, paper, ink, peach = ('#281c29','#513346','#cb829e','#ffd2bd') if night else ('#fff0ec','#f5cccf','#b34c70','#e8a483')
    s = [f'<rect width="1200" height="786" fill="{base}"/>']
    for x,y,scale,angle in [(605,69,.55,-19),(694,45,.85,12),(767,77,.46,-12),(1002,725,.34,47)]:
        s.append(f'<g transform="translate({x} {y}) rotate({angle}) scale({scale})">')
        for ring in range(3):
            for i in range(7-ring):
                a=i*360/(7-ring)+ring*19
                s.append(f'<path transform="rotate({a}) scale({1-ring*.25})" d="M 0 4 C -18 -13 -51 -29 -45 -58 C -43 -79 -25 -83 -16 -71 C -1 -92 26 -70 25 -47 C 22 -24 11 -5 0 4Z" fill="{paper if ring%2==0 else peach}" stroke="{ink}" stroke-width="1.4"/>')
        s.append(f'<circle r="7" fill="{ink}"/></g>')
    for y in range(202,786,24): s.append(f'<path d="M0 {y} H1200" stroke="{paper}" stroke-width="1"/>')
    return ''.join(s)

def theatre(night):
    bg, field, brass, fine = ('#10141b','#1d222a','#bf9757','#49505b') if night else ('#eee3cd','#f5ead6','#815f33','#b3a48c')
    s=[f'<rect width="1200" height="786" fill="{bg}"/>']
    for cx in [728]:
        s.append('<g transform="translate(364 639) scale(.5 .36)">')
        for i in range(17):
            a=pi+(pi*i/16); x,y=cx+202*cos(a),178+163*sin(a)
            s.append(f'<path d="M{cx} 178 L{x:.2f} {y:.2f}" stroke="{brass}" stroke-width="1.4"/>')
        for r in (70,85,135,147,199):s.append(f'<path d="M{cx-r} 178 A{r} {r*.8} 0 0 1 {cx+r} 178" fill="none" stroke="{fine}" stroke-width="2"/>')
        s.append('</g>')
    for i in (10,16):s.append(f'<rect x="{i}" y="{i}" width="{1200-i*2}" height="{786-i*2}" fill="none" stroke="{brass}"/>')
    for y in (157,164,744):s.append(f'<path d="M34 {y} H1166" stroke="{brass}"/>')
    return ''.join(s)

def botanical(night):
    bg, sea, line, leaf = ('#142e2a','#1b3934','#436f5b','#93b899') if night else ('#e3ede1','#cee0d0','#8cad91','#477a60')
    s=[f'<rect width="1200" height="786" fill="{bg}"/>']
    for i in range(21):
        pts=[]
        for j in range(161):
            a=j*pi/80;r=(46+i*10)*(1+.11*sin(3*a)+.09*cos(4*a));pts.append(f'{771+r*cos(a)*1.75:.1f},{46+r*sin(a)*.67:.1f}')
        s.append(f'<polygon points="{" ".join(pts)}" fill="none" stroke="{line}" stroke-width=".8"/>')
    for bx,by,deg,size in [(838,174,-40,1.07),(885,172,28,.88),(946,162,17,.69),(79,118,-13,.63)]:
        s.append(f'<g transform="translate({bx} {by}) rotate({deg}) scale({size})"><path d="M0 0 Q-8 -79 0 -152" fill="none" stroke="{leaf}" stroke-width="2"/>');
        for i in range(12):
            y=-8-i*11;w=(1-i/15)*31
            for d in [-1,1]:s.append(f'<path d="M-2 {y} q{d*w*.9} -2 {d*w} -22 Q{d*w*.4} {y-19} -2 {y}" fill="{sea}" stroke="{leaf}" stroke-width="1.2"/>')
        s.append('</g>')
    return ''.join(s)

def aviation(night):
    bg,grid,route,wing = ('#10283d','#284557','#70d3ef','#acc4d4') if night else ('#dceff7','#bad7e6','#12658c','#416c89')
    s=[f'<rect width="1200" height="786" fill="{bg}"/>']
    for x in range(0,1200,32):s.append(f'<path d="M{x} 0 V786" stroke="{grid}"/>')
    for y in range(0,786,32):s.append(f'<path d="M0 {y} H1200" stroke="{grid}"/>')
    s.append('<g transform="translate(-265 24) scale(.88 .84)">')
    for r in (42,74,108,139):s.append(f'<circle cx="767" cy="90" r="{r}" fill="none" stroke="{wing}" stroke-width=".8"/>')
    s.append(f'<path d="M380 170 Q580 178 699 107 T1035 26" fill="none" stroke="{route}" stroke-dasharray="7 5" stroke-width="2"/>');
    for x,y in [(699,107),(909,46)]:s.append(f'<circle cx="{x}" cy="{y}" r="6" fill="{bg}" stroke="{route}" stroke-width="2"/>')
    s.append(f'<g transform="translate(772 88) rotate(65)"><path d="M0 -65 Q6 -58 6 -22 L56 9 56 17 6 0 5 35 19 48 18 53 0 46 -18 53 -19 48 -5 35 -6 0 -56 17 -56 9 -6 -22 Q-6 -58 0 -65Z" fill="{wing}" stroke="{route}" stroke-width="2"/><path d="M0 -42 V40" stroke="{bg}"/></g>')
    s.append('</g>')
    return ''.join(s)

for name, draw in [('pink',petals),('gold',theatre),('green',botanical),('blue',aviation)]:
    for night in [False,True]:
        src='<svg xmlns="http://www.w3.org/2000/svg" width="1200" height="786" viewBox="0 0 1200 786">'+draw(night)+'</svg>'
        with fitz.open(stream=src.encode(),filetype='svg') as doc:
            doc[0].get_pixmap(alpha=False,matrix=fitz.Matrix(1.5,1.5)).save(OUT/f'{name}-{"night" if night else "day"}.png')
