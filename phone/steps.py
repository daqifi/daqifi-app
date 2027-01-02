print(sh('install','-r','kept/app.apk',t=200)[-80:])
# the question is dismissed with the home key, then refused, then refused again
start(20); tap(r"(?i)^don.t allow"); sh('shell','am force-stop '+P); start(12)
def connect(ip,port='9760',wait=12):
    e=[b for t,b,a in nodes() if a.get('class','').endswith('EditText')]
    print('boxes',e); b=e[0]; xy((b[0]+b[2])//2,(b[1]+b[3])//2)
    typ(ip); shot('typed'); key('BACK'); tap('^Connect$',wait=wait)
connect('10.0.2.99',wait=14); look('wrong-address')
#--
time.sleep(12); look('wrong-address-later')
#--
sh('shell','am force-stop '+P); start(12)
connect('10.0.2.2'); look('board')
#--
tap('^AI0$',wait=1); tap('^AI4$',wait=1); tap('^Start streaming$',wait=6); look('streaming')
tap('^Start recording$',wait=10)
sh('shell','input keyevent HOME'); time.sleep(8); shot('home-while-recording')
sh('shell','cmd statusbar expand-notifications'); time.sleep(3); look('notification-shade'); sh('shell','cmd statusbar collapse'); start(5)
tap('^Stop recording',wait=4); tap('^Stop streaming$',wait=4); look('recorded')
#--
tap('^Logged Data$',wait=4); look('logged')
tap('^Session 1,',wait=6); look('session'); key('BACK')
#--
tap('^Export$',wait=6); look('export'); shot('export-b')
#--
for w in ('Save','Share','Open'):
    look('before-'+w,False) if w=='Save' else None
