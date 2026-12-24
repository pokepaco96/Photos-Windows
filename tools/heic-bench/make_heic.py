"""Synthetic HEIC files without any library: ffmpeg encodes the HEVC still, this wraps it as HEIF.
make_heic.py OUT.heic IMAGE.png [--thumb 320] [--icc profile.icc] [--rotate 0|90|180|270] [--exif-date "2024:01:02 03:04:05"]"""
import struct,subprocess,sys,os,argparse,tempfile
def box(t,*b): b=b''.join(b); return struct.pack('>I',8+len(b))+t+b
def full(t,v,f,*b): return box(t,struct.pack('>I',(v<<24)|f),*b)
def hevc(png,scale=None,crf=18):
    tmp=os.path.join(os.environ.get('TEMP','.'),f'heic{os.getpid()}.mp4')
    size=f"w='if(gt(iw,ih),{scale},-2)':h='if(gt(iw,ih),-2,{scale})':" if scale else ''
    vf=['-vf',f"scale={size}out_color_matrix=bt709:out_range=pc,format=yuv420p"]
    subprocess.run(['ffmpeg','-v','error','-y','-i',png,*vf,'-frames:v','1','-c:v','libx265','-x265-params',f'log-level=error:info=0:keyint=1:crf={crf}:range=full:colorprim=bt709:transfer=iec61966-2-1:colormatrix=bt709','-color_range','pc','-tag:v','hvc1',tmp],check=True)
    d=open(tmp,'rb').read(); os.remove(tmp)
    i=d.index(b'hvcC'); n=struct.unpack('>I',d[i-4:i])[0]; cfg=d[i+4:i-4+n]
    j=d.index(b'mdat'); m=struct.unpack('>I',d[j-4:j])[0]; data=d[j+4:j-4+m]
    k=d.index(b'hvc1',d.index(b'stsd')); w,h=struct.unpack('>HH',d[k+28:k+32]); return cfg,data,w,h
def make(out,png,thumb=None,icc=None,rotate=0,date=None):
    items=[]; props=[]; assoc={}
    def prop(b):
        props.append(b); return len(props)
    colr=prop(box(b'colr',b'prof',icc)) if icc else prop(box(b'colr',b'nclx',struct.pack('>HHHB',1,13,1,0x80)))
    rot=prop(box(b'irot',bytes([(360-rotate)//90%4]))) if rotate else None
    pixi=prop(full(b'pixi',0,0,b'\3\x08\x08\x08'))
    for n,(iid,scale) in enumerate([(1,None)]+([(2,thumb)] if thumb else [])):
        cfg,data,w,h=hevc(png,scale); a=[(prop(box(b'hvcC',cfg)),1),(prop(full(b'ispe',0,0,struct.pack('>II',w,h))),0),(colr,0),(pixi,0)]
        if rot: a.append((rot,1))
        items.append((iid,b'hvc1',data)); assoc[iid]=a
    if date:
        s=date.encode()+b'\0'; exif=b'II*\0'+struct.pack('<I',8)+struct.pack('<H',1)+struct.pack('<HHII',0x8769,4,1,26)+struct.pack('<I',0)+struct.pack('<H',1)+struct.pack('<HHII',0x9003,2,len(s),44)+struct.pack('<I',0)+s
        items.append((3,b'Exif',struct.pack('>I',6)+b'Exif\0\0'+exif))
    infe=b''.join(full(b'infe',2,1 if i==2 else 0,struct.pack('>HH',i,0),t,b'\0') for i,t,_ in items)
    iinf=full(b'iinf',0,0,struct.pack('>H',len(items)),infe)
    refs=b''.join(box(t,struct.pack('>HHH',f,1,1)) for t,f in ([(b'thmb',2)] if thumb else [])+([(b'cdsc',3)] if date else []))
    ipma=full(b'ipma',0,0,struct.pack('>I',len(assoc)),*[struct.pack('>HB',i,len(a))+bytes((e<<7)|p for p,e in a) for i,a in assoc.items()])
    iprp=box(b'iprp',box(b'ipco',*props),ipma)
    def meta(base):
        loc=b''; at=base
        for i,_,d in items: loc+=struct.pack('>HHHII',i,0,1,at,len(d)); at+=len(d)
        return full(b'meta',0,0,full(b'hdlr',0,0,struct.pack('>I',0)+b'pict'+bytes(13)),full(b'pitm',0,0,struct.pack('>H',1)),full(b'iloc',0,0,b'\x44\0',struct.pack('>H',len(items)),loc),iinf,*([full(b'iref',0,0,refs)] if refs else []),iprp)
    ftyp=box(b'ftyp',b'heic',struct.pack('>I',0),b'mif1',b'heic'); size=len(ftyp)+len(meta(0))+8
    open(out,'wb').write(ftyp+meta(size)+box(b'mdat',*[d for _,_,d in items]))
if __name__=='__main__':
    p=argparse.ArgumentParser(); p.add_argument('out'); p.add_argument('png'); p.add_argument('--thumb',type=int); p.add_argument('--icc'); p.add_argument('--rotate',type=int,default=0); p.add_argument('--exif-date'); a=p.parse_args()
    make(a.out,a.png,a.thumb,open(a.icc,'rb').read() if a.icc else None,a.rotate,a.exif_date); print(a.out,os.path.getsize(a.out))
