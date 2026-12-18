import random,shutil,subprocess,sys,os
RT=os.path.join(os.path.dirname(os.path.abspath(__file__)),"..","..","out","recotest.exe")
src,area_from,area_to,n=sys.argv[1],int(sys.argv[2]),int(sys.argv[3]),int(sys.argv[4])
bad=0
for i in range(n):
    subprocess.run(['cp','--sparse=always',src,'fz.img'])
    with open('fz.img','r+b') as f:
        for k in range(random.randint(5,400)):
            f.seek(random.randrange(area_from,area_to)); f.write(bytes([random.randrange(256)]*random.randint(1,40)))
    try:
        p=subprocess.run(['mono',RT,'fsall','fz.img','fzout'],capture_output=True,timeout=120)
        if p.returncode!=0 or b'Unhandled' in p.stderr: bad+=1; print('FALHA',i,p.stderr[-400:])
    except subprocess.TimeoutExpired: bad+=1; print('TIMEOUT',i)
print('iteracoes',n,'falhas',bad)
