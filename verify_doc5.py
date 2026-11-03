import struct, sys
sys.stdout.reconfigure(encoding='utf-8')
data = open(r'samples\CSZR-103C-sample.doc','rb').read()
def u16(b,o): return struct.unpack_from('<H',b,o)[0]
def u32(b,o): return struct.unpack_from('<I',b,o)[0]
sector_size = 1 << u16(data,30); mini_size = 1 << u16(data,32)
def soff(sec): return (sec+1)*sector_size
difat = [u32(data,76+4*i) for i in range(109)]
nxt = u32(data,68); cnt = u32(data,72)
while nxt < 0xFFFFFFFA and cnt:
    off = soff(nxt); per = sector_size//4
    difat += [u32(data,off+4*j) for j in range(per-1)]
    nxt = u32(data,off+4*(per-1)); cnt -= 1
fat = []
for s in difat[:u32(data,44)]:
    off = soff(s); fat += [u32(data,off+4*j) for j in range(sector_size//4)]
def chain(start):
    seen=set(); out=[]; s=start
    while s < 0xFFFFFFFA and s not in seen:
        seen.add(s); out.append(s)
        s = fat[s] if s < len(fat) else 0xFFFFFFFE
    return out
dir_bytes = b''.join(data[soff(s):soff(s)+sector_size] for s in chain(u32(data,48)))
entries = {}
for i in range(0,len(dir_bytes),128):
    e = dir_bytes[i:i+128]; nl = u16(e,64)
    name = e[0:nl-2].decode('utf-16-le') if nl>=2 else ''
    if name: entries[name] = (e[66], u32(e,116), struct.unpack_from('<Q',e,120)[0] & 0xFFFFFFFF)
def read_stream(name):
    typ,start,size = entries[name]
    if size < 4096:
        root = entries['Root Entry']
        mf=[]
        for s in chain(u32(data,60)):
            off=soff(s); mf += [u32(data,off+4*j) for j in range(sector_size//4)]
        ms = b''.join(data[soff(s):soff(s)+sector_size] for s in chain(root[1]))
        out=b''; s=start; w=0
        while s < 0xFFFFFFFA and w < size:
            c=min(mini_size,size-w); out += ms[s*mini_size:s*mini_size+c]; w += c
            s = mf[s] if s < len(mf) else 0xFFFFFFFE
        return out
    return b''.join(data[soff(s):soff(s)+sector_size] for s in chain(start))[:size]

word = read_stream('WordDocument'); flags = u16(word,0x0A)
table = read_stream('1Table' if (flags & 0x200) else '0Table')
csw = u16(word,32); cslw_off = 34+csw*2; cslw = u16(word,cslw_off)
longs_off = cslw_off+2; fc_off = longs_off+cslw*4+2
ccp_text = u32(word,longs_off+12)
def fclcb(i): return struct.unpack_from('<II', word, fc_off+i*8)

styles = {}
fc0,lcb0 = fclcb(0)
stsh = table[fc0:fc0+lcb0]
cbStshi = u16(stsh,0); cstd = u16(stsh,2); cbBase = u16(stsh,4)
pos = 2+cbStshi
for istd in range(cstd):
    cbStd = u16(stsh,pos); pos += 2
    std = stsh[pos:pos+cbStd]; pos += cbStd
    if len(std)<2: continue
    sti = u16(std,0) & 0x0FFF
    name=''
    if cbBase+2 <= cbStd:
        cch = u16(std,cbBase)
        if cbBase+2+cch*2 <= cbStd: name = std[cbBase+2:cbBase+2+cch*2].decode('utf-16-le')
    styles[istd] = (sti,name)

fc,lcb = fclcb(33)
clx = table[fc:fc+lcb]; i=0
while i<len(clx) and clx[i]==1: i += 3+u16(clx,i+1)
lcb2 = u32(clx,i+1); plc = clx[i+5:i+5+lcb2]; n=(lcb2-4)//12
text=''; fcs=[]
for k in range(n):
    cp_s = u32(plc,4*k); cp_e = u32(plc,4*(k+1))
    v = u32(plc,4*(n+1)+8*k+2)
    comp = bool(v & 0x40000000)
    start = (v & 0x3FFFFFFF)//2 if comp else v
    cnt = min(cp_e-cp_s, ccp_text-len(text))
    if comp: text += word[start:start+cnt].decode('cp1252'); fcs += list(range(start,start+cnt))
    else: text += word[start:start+2*cnt].decode('utf-16-le'); fcs += list(range(start,start+2*cnt,2))

def sprms(buf):
    out = {}; i=0
    while i+2 <= len(buf):
        op = u16(buf,i); i+=2
        if op>>13 in (0,1): sz=1
        elif op>>13 in (2,4,5): sz=2
        elif op>>13==3: sz=4
        elif op>>13==7: sz=3
        else:
            if i>=len(buf): return out
            sz = u16(buf,i)+1 if op==0xD608 and i+2<=len(buf) else buf[i]+1
        if i+sz>len(buf): break
        out[op]=buf[i:i+sz]; i+=sz
    return out

fcp,lcp = fclcb(13)
b = table[fcp:fcp+lcp]; m=(lcp-4)//8
def papx_at(fc):
    for k in range(m):
        pn = u32(b,4*(m+1)+4*k) & 0x3FFFFF
        if (pn+1)*512>len(word): continue
        page = word[pn*512:pn*512+512]; count = page[511]
        for r in range(count):
            st = u32(page,4*r); en = u32(page,4*(r+1))
            if st <= fc < en:
                return page,count,r
    return None

def decode(page,count,r,interp):
    bof = page[4*(count+1)+(4 if interp=='spec' else 13*r - r + r*13)] if interp=='spec' else page[4*(count+1)+13*r]
    if bof==0: return ('default',{})
    p=bof*2
    if p>=512: return ('OOB',{})
    if page[p]==0:
        ln=2*page[p+1]; ds=p+2   # C# exact
    else:
        ln=2*page[p]-1; ds=p+1
    ln = min(ln, 511-ds)
    if ln<2: return ('short',{})
    istd = u16(page,ds)
    sp = sprms(page[ds+2:ds+2+ln-2])
    return (istd,sp)

targets = []
# real heading: find the second occurrence of "3.1.4" (after the TOC)
first = text.find('3.1.4')
second = text.find('3.1.4', first+1)
mark = text.find('\r', second)
targets.append((second, mark, 'REAL 3.1.4 heading'))
hdr = text.find('元件編碼')
targets.append((hdr, text.find('\r', hdr), 'BOM header row'))
toc1 = text.find('目錄', 0)
targets.append((toc1, text.find('\r', toc1), 'first paragraph 目錄'))
for st_cp, mk_cp, label in targets:
    fc_val = fcs[mk_cp]
    rr = papx_at(fc_val)
    print('===', label, 'cp', st_cp, 'mark cp', mk_cp, 'fc', fc_val, 'text:', repr(text[st_cp:mk_cp][:30]))
    if rr is None:
        print('  NO RUN'); continue
    page,count,r = rr
    for interp in ('spec','code'):
        istd,sp = decode(page,count,r,interp)
        nm = styles.get(istd,('?','?'))[1]
        keys = [hex(k) for k in sp]
        print('  ',interp,'istd',istd,'style',nm,'keys',keys[:10], 'inTable',sp.get(0x2416), 'outline',sp.get(0x2640))
