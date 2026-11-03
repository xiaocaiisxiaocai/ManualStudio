import struct, sys

data = open(r'samples\CSZR-103C-sample.doc','rb').read()

def u16(b,o): return struct.unpack_from('<H',b,o)[0]
def u32(b,o): return struct.unpack_from('<I',b,o)[0]

assert data[:8] == b'\xd0\xcf\x11\xe0\xa1\xb1\x1a\xe1'
sector_size = 1 << u16(data,30)
mini_size = 1 << u16(data,32)
fat_sectors = u32(data,44)
dir_start = u32(data,48)
mini_fat_start = u32(data,60)
difat_start = u32(data,68)
difat_count = u32(data,72)

def soff(sec): return (sec+1)*sector_size

difat = [u32(data,76+4*i) for i in range(109)]
nxt = difat_start
cnt = difat_count
while nxt < 0xFFFFFFFA and cnt:
    off = soff(nxt)
    per = sector_size//4
    difat += [u32(data,off+4*j) for j in range(per-1)]
    nxt = u32(data,off+4*(per-1))
    cnt -= 1

fat = []
for s in difat[:fat_sectors]:
    off = soff(s)
    fat += [u32(data,off+4*j) for j in range(sector_size//4)]

def chain(start):
    seen=set(); out=[]; s=start
    while s < 0xFFFFFFFA and s not in seen:
        seen.add(s); out.append(s)
        s = fat[s] if s < len(fat) else 0xFFFFFFFE
    return out

dir_bytes = b''.join(data[soff(s):soff(s)+sector_size] for s in chain(dir_start))
entries = {}
for i in range(0,len(dir_bytes),128):
    e = dir_bytes[i:i+128]
    nl = u16(e,64)
    name = e[0:nl-2].decode('utf-16-le') if nl>=2 else ''
    if name:
        entries[name] = (e[66], u32(e,116), struct.unpack_from('<Q',e,120)[0] & 0xFFFFFFFF)

def read_stream(name):
    typ,start,size = entries[name]
    if size < 4096:
        root = entries['Root Entry']
        mf=[]
        for s in chain(mini_fat_start):
            off = soff(s)
            mf += [u32(data,off+4*j) for j in range(sector_size//4)]
        mstream = b''.join(data[soff(s):soff(s)+sector_size] for s in chain(root[1]))
        out=b''; s=start; w=0
        while s < 0xFFFFFFFA and w < size:
            c = min(mini_size, size-w)
            out += mstream[s*mini_size:s*mini_size+c]
            w += c
            s = mf[s] if s < len(mf) else 0xFFFFFFFE
        return out
    return b''.join(data[soff(s):soff(s)+sector_size] for s in chain(start))[:size]

word = read_stream('WordDocument')
flags = u16(word,0x0A)
table = read_stream('1Table' if (flags & 0x200) else '0Table')
data_stream = read_stream('Data')
print('word stream len', len(word), 'table len', len(table), 'data len', len(data_stream))

csw = u16(word,32)
cslw_off = 34 + csw*2
cslw = u16(word,cslw_off)
longs_off = cslw_off + 2
fc_off = longs_off + cslw*4 + 2
ccp_text = u32(word, longs_off+12)
print('ccpText', ccp_text)

fc,lcb = struct.unpack_from('<II', word, fc_off+33*8)
clx = table[fc:fc+lcb]
i = 0
while i < len(clx) and clx[i]==1:
    i += 3 + u16(clx,i+1)
assert clx[i]==2
lcb2 = u32(clx,i+1)
plc = clx[i+5:i+5+lcb2]
n = (lcb2-4)//12
print('pieces n =', n)

def piece_text(interp):
    out=[]
    for k in range(n):
        cp_start = u32(plc,4*k); cp_end = u32(plc,4*(k+1))
        pcd = 4*(n+1)+8*k
        if interp=='spec':   # flags word at PCD+0
            flags4 = u32(plc,pcd)
            compressed = bool(flags4 & 0x40000000)
            fc0 = flags4 & 0x3FFFFFFF
            start = fc0//2 if compressed else fc0
        else:                # as the C# code: uint32 at PCD+2
            v = u32(plc,pcd+2)
            compressed = bool(v & 0x40000000)
            start = (v & 0x3FFFFFFF)//2 if compressed else v
        cnt = cp_end-cp_start
        try:
            t = word[start:start+cnt].decode('cp1252') if compressed else word[start:start+2*cnt].decode('utf-16-le')
            out.append((k,cp_start,cp_end,plc[pcd:pcd+8].hex(),start,compressed,t[:24]))
        except Exception as ex:
            out.append((k,cp_start,cp_end,plc[pcd:pcd+8].hex(),start,compressed,'ERR '+repr(ex)))
    return out

for interp in ('spec','code'):
    print('==== interp', interp)
    for row in piece_text(interp)[:6]:
        print(row)

# PAPX / CHPX FKP check
fcp, lcp = struct.unpack_from('<II', word, fc_off+13*8)
fcc, lcc = struct.unpack_from('<II', word, fc_off+12*8)
print('papx plc', fcp, lcp, ' chpx plc', fcc, lcc)

def fkps(fc,lcb):
    b = table[fc:fc+lcb]
    m = (lcb-4)//8
    for k in range(m):
        pn = u32(b,4*(m+1)+4*k) & 0x3FFFFF
        if (pn+1)*512 > len(word): continue
        page = word[pn*512:pn*512+512]
        yield page

def papx_interps(page,count,r):
    # spec: rgbx at 4*(count+1)+4+r (1 byte)
    return {
      'spec(+4)': page[4*(count+1)+4+r],
      'code(13*r)': page[4*(count+1)+13*r],
    }

print('--- PAPX fkps')
n_pap = 0
for page in fkps(fcp,lcp):
    count = page[511]
    n_pap += 1
    if n_pap <= 3:
        for r in range(min(3,count)):
            for name, b in papx_interps(page,count,r).items():
                if b==0: istd='0(skip)'
                else:
                    p = b*2
                    if p>=512: istd='OOB'
                    elif page[p]==0:
                        ln = 2*page[p+1]; ds = p+2
                        istd = u16(page,ds) if ds+2<=511 and ln>=2 else 'short'
                    else:
                        ln = 2*page[p]-1; ds = p+1
                        istd = u16(page,ds) if ds+2<=511 and ln>=2 else 'short'
                print('  page',n_pap,'count',count,'r',r,name,'b=',b,'istd=',istd)

print('--- CHPX fkps')
n_ch = 0
for page in fkps(fcc,lcc):
    count = page[511]
    n_ch += 1
    if n_ch <= 3:
        for r in range(min(3,count)):
            # spec: bx at 4*(count+1)+4+r ; code: 4*(count+1)+r
            for name, idx in (('spec(+4)',4*(count+1)+4+r),('code(no pn)',4*(count+1)+r)):
                off = page[idx]*2
                if off==0: cb='0'
                elif off>=512: cb='OOB'
                else: cb = page[off]
                print('  page',n_ch,'count',count,'r',r,name,'bx*2=',off,'cb=',cb)
