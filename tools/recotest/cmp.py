import hashlib,os,sys
ref={}
for l in open('/tmp/rt/samples.sha'):
    h,n=l.split(); ref[h]=n
root=sys.argv[1]; ok=[];bad=[]
for d,_,fs in os.walk(root):
    for f in fs:
        if f=='relatorio.csv': continue
        p=os.path.join(d,f); h=hashlib.sha256(open(p,'rb').read()).hexdigest()
        (ok if h in ref else bad).append((os.path.relpath(p,root), ref.get(h,'')))
print('identicos:',len(ok),'| diferentes:',len(bad))
for p,n in sorted(ok): print('  OK ',p,'=',n)
for p,n in sorted(bad): print('  XX ',p, os.path.getsize(os.path.join(root,p)))
found=set(n for _,n in ok)
if len(sys.argv)>2: print('faltando:',sorted(set(ref.values())-found))
