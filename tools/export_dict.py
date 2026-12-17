# -*- coding: utf-8 -*-
"""Export LunaTranslator's gogh translation memory into the mod's built-in dictionary.

Source DB : cache/translation_record/gogh_*.sqlite  table artificialtrans(id, source, machineTrans, origin)
Output    : resources/dict.tsv  (source<TAB>translation, UTF-8 no BOM, LF)
"""
import sqlite3, json, io, os, re, sys

LUNA = os.environ.get('LUNA_TRANSLATION_RECORD_DIR', '')
if not LUNA:
    sys.exit('set LUNA_TRANSLATION_RECORD_DIR to LunaTranslator cache\\translation_record')
if not os.path.isdir(LUNA):
    sys.exit('LUNA_TRANSLATION_RECORD_DIR not found: ' + LUNA)
DB = None
for f in os.listdir(LUNA):
    if f.startswith('gogh_') and f.endswith('.sqlite'):
        DB = os.path.join(LUNA, f)
        break
assert DB, 'gogh sqlite not found'

OUT_DIR = os.path.normpath(os.path.join(os.path.dirname(os.path.abspath(__file__)), '..', 'resources'))
os.makedirs(OUT_DIR, exist_ok=True)
OUT = os.path.join(OUT_DIR, 'dict.tsv')

KANA = re.compile('[\u3040-\u30ff\u30fc]')
HANGUL = re.compile('[\uac00-\ud7a3]')
HAN = re.compile('[\u4e00-\u9fff]')
LATIN = re.compile('[A-Za-z]')
NUMONLY = re.compile(r'^[\d\s:.\-/]+$')

c = sqlite3.connect(DB)
entries = {}
line_pairs = {}
rows = 0
kept = 0
for src, mt in c.execute('select source, machineTrans from artificialtrans'):
    rows += 1
    try:
        j = json.loads(mt)
    except Exception:
        continue
    tgt = j.get('youdaodict')
    if not tgt:
        vals = [v for v in j.values() if isinstance(v, str) and v.strip()]
        tgt = vals[0] if vals else ''
    s = (src or '').strip()
    t = (tgt or '').strip()
    if not s or not t or s == t:
        continue
    # only keep pairs whose target is Chinese (the mod's target language)
    if not HAN.search(t):
        continue
    kept += 1
    entries[s] = t
    # line-level pairs when line counts match
    sl, tl = s.split('\n'), t.split('\n')
    if len(sl) == len(tl) and len(sl) > 1:
        for a, b in zip(sl, tl):
            a, b = a.strip(), b.strip()
            if not a or not b or a == b:
                continue
            if NUMONLY.match(a):
                continue
            if not HAN.search(b):
                continue
            line_pairs[a] = b

# line pairs are more reusable than whole-panel strings; whole-string exact match wins
merged = dict(line_pairs)
merged.update(entries)

with io.open(OUT, 'w', encoding='utf-8', newline='\n') as f:
    for s, t in sorted(merged.items()):
        if '\t' in s or '\n' in s:
            continue
        f.write(s + '\t' + t + '\n')

# stats
st_kana = st_hangul = st_latin = st_other = 0
for s in merged:
    if KANA.search(s):
        st_kana += 1
    elif HANGUL.search(s):
        st_hangul += 1
    elif LATIN.search(s):
        st_latin += 1
    else:
        st_other += 1
print('rows=%d kept_pairs=%d exact=%d line=%d merged=%d' % (rows, kept, len(entries), len(line_pairs), len(merged)))
print('src_lang kana=%d hangul=%d latin=%d other=%d' % (st_kana, st_hangul, st_latin, st_other))
print('out=%s size=%d' % (OUT, os.path.getsize(OUT)))
