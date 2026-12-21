"""Compile direct Tatoeba pairs into a standalone read-only example index.
Pass the directory containing per-language .tsv.bz2 exports and a new output path.
"""
import bz2, ctypes, hashlib, json, re, sqlite3, sys
from pathlib import Path

root,output=map(Path,sys.argv[1:3])
if output.exists(): raise FileExistsError(output)
files={}
def rows(name):
    path = root/(name+'.tsv.bz2')
    files[path.name]=hashlib.sha256(path.read_bytes()).hexdigest()
    with bz2.open(path,'rt',encoding='utf8') as f:
        for line in f:
            yield line.rstrip('\r\n').split('\t')
def simplified(text):
    buf=ctypes.create_unicode_buffer(len(text)*2+8)
    if ctypes.windll.kernel32.LCMapStringW(0x804,0x02000000,text,-1,buf,len(buf)): return buf.value
    return text
def load(lang,allowed):
    out={}
    for r in rows(lang+'_sentences_detailed'):
        if len(r)!=6 or r[0] not in allowed or r[1]!=lang or r[3] in ('','\\N'):continue
        if len(r[2])<2 or len(r[2])>130 or 'http' in r[2] or '\ufffd' in r[2]:continue
        out[r[0]]=(r[2],r[3])
    return out
links={lang:list(rows('cmn-'+lang+'_links')) for lang in ('eng','jpn')}
ch=load('cmn',{a for pairs in links.values() for a,b in pairs})
db=sqlite3.connect(output)
db.executescript("""
CREATE TABLE pairs(id INTEGER PRIMARY KEY, lang TEXT, zh TEXT, other TEXT, ch_id INTEGER, other_id INTEGER, ch_by TEXT, other_by TEXT);
CREATE TABLE terms(lang TEXT, token TEXT, pair_id INTEGER, PRIMARY KEY(lang,token,pair_id)) WITHOUT ROWID;
CREATE TABLE provenance(name TEXT, sha256 TEXT);
""")
for lang,code in [('jpn','jp'),('eng','en')]:
    foreign=load(lang,{b for a,b in links[lang] if a in ch})
    pairs=set()
    for a,b in links[lang]:
        if a not in ch or b not in foreign: continue
        zh,author=ch[a]
        other,other_author=foreign[b]
        if not re.search('[一-鿿]',zh) or zh==other: continue
        if lang=='jpn' and not re.search('[ぁ-ヺ]',other): continue
        if lang=='eng' and not re.search('[A-Za-z]',other): continue
        pairs.add((len(zh)+len(other),a,b,zh,other,author,other_author))
    seen=set()
    for _,a,b,zh,other,author,other_author in sorted(pairs):
        zh=simplified(zh)
        if (zh,other) in seen: continue
        seen.add((zh,other))
        cur=db.execute("INSERT INTO pairs(lang,zh,other,ch_id,other_id,ch_by,other_by) VALUES(?,?,?,?,?,?,?)",
                       (code,zh,other,a,b,author,other_author))
        for key,text in [('zh',zh),(code,other)]:
            tokens=set(re.findall("[a-z]+(?:['’][a-z]+)?",text.lower())) if key=='en' else set(
                text[i:i+2] for i in range(len(text)-1) if text[i:i+2].isalpha())
            db.executemany('INSERT INTO terms VALUES(?,?,?)',((key,t,cur.lastrowid) for t in sorted(tokens)))
    db.commit()
    print(code,len(seen),flush=True)
db.executemany('INSERT INTO provenance VALUES(?,?)',sorted(files.items()))
db.commit()
print(db.execute("PRAGMA integrity_check").fetchone(),db.execute('select count(*) from terms').fetchone(),flush=True)
db.close()
