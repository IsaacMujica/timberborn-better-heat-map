"""Offline tool: draw one or more Better Heat Map CSV exports (<name>-<time>-movement.csv) over a save's roads.

  python -I scripts/render_heatmap.py --out heat.html run1-movement.csv [run2-movement.csv ...]
  python -I scripts/render_heatmap.py --save "Documents/Timberborn/Saves/My Town/My Town (57).timber" --out heat.html run.csv

Several CSVs are summed cell by cell. With --save, Path tiles are drawn grey and the busiest off-road 4x4 m areas
(walking time where no path tile is in that column) are listed as road candidates. The mod writes the same pages
itself; this script is for combining runs and adding the save's roads.
"""
import argparse, collections, csv, json, zipfile


def load_csvs(paths):
    """Sum every layer column over all files. Returns (layer names, {layer: {(x, y): value}}, width, height)."""
    sums, names, w, h = collections.defaultdict(collections.Counter), None, 0, 0
    for path in paths:
        with open(path, newline='', encoding='utf-8') as f:
            reader = csv.DictReader(f)
            names = names or [n for n in reader.fieldnames if n not in ('x', 'y')]
            for r in reader:
                x, y = int(r['x']), int(r['y'])
                w, h = max(w, x + 1), max(h, y + 1)
                for n in names:
                    v = float(r[n])
                    if v: sums[n][(x, y)] += v
    return names or [], sums, w, h


def load_roads(save):
    with zipfile.ZipFile(save) as z:
        ents = json.loads(z.read('world.json'))['Entities']
    return {(e['Components']['BlockObject']['Coordinates']['X'], e['Components']['BlockObject']['Coordinates']['Y'])
            for e in ents if e.get('Template') == 'Path' and 'BlockObject' in e.get('Components', {})}


def off_road_areas(walk, roads, top=20):
    blocks = collections.Counter()
    for (x, y), v in walk.items():
        if (x, y) not in roads: blocks[(x // 4 * 4, y // 4 * 4)] += v
    return [[x, y, round(v, 1)] for (x, y), v in blocks.most_common(top)]


def main(argv=None):
    ap = argparse.ArgumentParser()
    ap.add_argument('--save', help='.timber file, for roads and off-road areas')
    ap.add_argument('--out', required=True)
    ap.add_argument('csv', nargs='+')
    a = ap.parse_args(argv)
    names, sums, w, h = load_csvs(a.csv)
    roads = load_roads(a.save) if a.save else set()
    w, h = max([w] + [x + 1 for x, _ in roads]), max([h] + [y + 1 for _, y in roads])
    data = {'w': w, 'h': h, 'roads': sorted(roads), 'offroad': off_road_areas(sums['walk_s'], roads) if roads else [],
            'layers': {n: [[x, y, round(v, 3)] for (x, y), v in sums[n].items()] for n in names}}
    with open(a.out, 'w', encoding='utf-8') as f:
        f.write(PAGE.replace('/*DATA*/', json.dumps(data, separators=(',', ':'))))
    print(json.dumps({n: round(sum(sums[n].values()), 1) for n in names}))


PAGE = r'''<!DOCTYPE html><html lang="en"><head><meta charset="utf-8"><title>City Heat Map</title>
<style>body{font:14px system-ui,sans-serif;margin:16px;background:#fafaf7;color:#222}canvas{border:1px solid #ccc;image-rendering:pixelated;max-width:100%}
.row{display:flex;gap:24px;flex-wrap:wrap}td,th{padding:2px 8px;text-align:right}</style></head><body><h1>City Heat Map</h1>
<label>Layer <select id="l"></select></label> <label><input type="checkbox" id="r" checked> roads</label> <span id="s"></span>
<div class="row"><canvas id="c"></canvas><div><h3>Off-road hot spots (4x4 m)</h3><table id="t"><tr><th>x</th><th>y</th><th>walking s</th></tr></table></div></div>
<script>const D=/*DATA*/;const S=Math.max(1,Math.floor(768/Math.max(D.w,D.h))),c=document.getElementById('c'),g=c.getContext('2d'),l=document.getElementById('l');
c.width=D.w*S;c.height=D.h*S;for(const k of Object.keys(D.layers))l.add(new Option(k,k));
for(const [x,y,v] of D.offroad){const r=document.getElementById('t').insertRow();r.insertCell().textContent=x;r.insertCell().textContent=y;r.insertCell().textContent=v}
function draw(){g.fillStyle='#fff';g.fillRect(0,0,c.width,c.height);if(document.getElementById('r').checked){g.fillStyle='#d8d8d8';for(const [x,y] of D.roads)g.fillRect(x*S,(D.h-1-y)*S,S,S)}
const a=D.layers[l.value]||[];let mx=0,sum=0;for(const p of a){mx=Math.max(mx,p[2]);sum+=p[2]}const L=Math.log1p(mx||1);
for(const [x,y,v] of a){const f=Math.log1p(v)/L;g.fillStyle=`hsla(${60-60*f},100%,${55-15*f}%,${0.35+0.65*f})`;g.fillRect(x*S,(D.h-1-y)*S,S,S)}
document.getElementById('s').textContent=`${a.length} cells, total ${sum.toFixed(1)}`}
document.querySelectorAll('input,select').forEach(i=>i.onchange=draw);draw();</script></body></html>'''

if __name__ == '__main__':
    main()
