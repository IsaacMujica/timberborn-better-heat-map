# Usage: python -I contact_sheet.py <chrome.exe> <icon folder> <out.png>
# All icons on one dark panel, 4 per row, each at 64 px and at 24 px, photographed with headless Chrome.
import json, os, subprocess, sys, tempfile
here = os.path.dirname(os.path.abspath(__file__))
chrome, icons, out = sys.argv[1], os.path.abspath(sys.argv[2]), os.path.abspath(sys.argv[3])
names = list(json.load(open(os.path.join(here, 'icons.json'), encoding='utf-8')))
cells = ''.join(f'<div class="c"><img src="file:///{os.path.join(icons, n + ".png").replace(chr(92), "/")}" width="64">'
                f'<img src="file:///{os.path.join(icons, n + ".png").replace(chr(92), "/")}" width="24"><span>{n}</span></div>' for n in names)
rows = (len(names) + 3) // 4
html = ('<html><body style="margin:0;background:#262c24;font:13px sans-serif;color:rgb(214,190,138)">'
        '<style>.c{display:inline-flex;flex-wrap:wrap;align-items:center;gap:14px;width:150px;height:120px;padding:10px;box-sizing:border-box}'
        '.c span{width:100%}</style>' + cells + '</body></html>')
with tempfile.TemporaryDirectory() as tmp:
    page = os.path.join(tmp, 'sheet.html')
    open(page, 'w', encoding='utf-8').write(html)
    subprocess.run([chrome, '--headless=new', '--disable-gpu', '--hide-scrollbars', '--force-device-scale-factor=1',
                    '--allow-file-access-from-files', f'--window-size=600,{rows * 120}', '--screenshot=' + out,
                    '--user-data-dir=' + os.path.join(tmp, 'profile'), 'file:///' + page.replace(chr(92), '/')],
                   check=True, capture_output=True, timeout=60)
print(out)
