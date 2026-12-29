"""Self-check for scripts/render_heatmap.py: python -I tests/test_render_heatmap.py"""
import json, os, sys, tempfile, zipfile

sys.path.insert(0, os.path.join(os.path.dirname(os.path.abspath(__file__)), '..', 'scripts'))
import render_heatmap as r

HEADER = 'x,y,walk_s,zip_s,walk_m,zip_m,builders_s,haulers_s,harvest_s,planting_s,needs_s,work_s,idle_s,other_s\n'

with tempfile.TemporaryDirectory() as d:
    a, b, save, out = (os.path.join(d, n) for n in ('a.csv', 'b.csv', 's.timber', 'o.html'))
    open(a, 'w').write(HEADER + '1,2,1.5,0,2,0,1.5,0,0,0,0,0,0,0\n')
    open(b, 'w').write(HEADER + '1,2,0.5,0,1,0,0,0.5,0,0,0,0,0,0\n9,9,3,1,4,6,0,0,0,0,0,0,4,0\n')
    names, sums, w, h = r.load_csvs([a, b])
    assert names[0] == 'walk_s' and len(names) == 12, names
    assert sums['walk_s'][(1, 2)] == 2.0 and sums['zip_m'][(9, 9)] == 6.0, sums
    assert (w, h) == (10, 10)
    with zipfile.ZipFile(save, 'w') as z:
        z.writestr('world.json', json.dumps({'Entities': [
            {'Template': 'Path', 'Components': {'BlockObject': {'Coordinates': {'X': 1, 'Y': 2, 'Z': 3}}}},
            {'Template': 'Lodge', 'Components': {'BlockObject': {'Coordinates': {'X': 9, 'Y': 9, 'Z': 3}}}}]}))
    roads = r.load_roads(save)
    assert roads == {(1, 2)}, roads
    assert r.off_road_areas(sums['walk_s'], roads) == [[8, 8, 3.0]]
    r.main(['--save', save, '--out', out, a, b])
    html = open(out, encoding='utf-8').read()
    assert '"offroad":[[8,8,3.0]]' in html and '/*DATA*/' not in html
print('render_heatmap self-check ok')
