import random,subprocess,sys,os
RT=os.path.join(os.path.dirname(os.path.abspath(__file__)),"..","..","out","recotest.exe")
src,a,b,n=sys.argv[1],int(sys.argv[2]),int(sys.argv[3]),int(sys.argv[4]); bad=0
for i in range(n):
    subprocess.run(['cp','--sparse=always',src,'fzc.img'])
    with open('fzc.img','r+b') as f:
        for k in range(random.randint(20,300)):
            f.seek(random.randrange(a,b)); f.write(bytes([random.randrange(256) for _ in range(random.randint(1,64))]))
    try:
        p=subprocess.run(['mono',RT,'carve','fzc.img','fzcout'],capture_output=True,timeout=300)
        if p.returncode!=0: bad+=1; print('FALHA',i,p.stderr[-300:])
        else: print(i, p.stdout.split(b'\n')[0].decode())
    except subprocess.TimeoutExpired: bad+=1; print('TIMEOUT',i)
print('falhas',bad)
