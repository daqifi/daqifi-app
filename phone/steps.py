print(sh('install','-r','kept/app.apk',t=200)[-80:])
start(20); tap(r"^Allow$",wait=3)
def connect(ip,wait=12):
    e=[b for t,b,a in nodes() if a.get('class','').endswith('EditText')]; b=e[0]; xy((b[0]+b[2])//2,(b[1]+b[3])//2)
    typ(ip); key('BACK'); tap('^Connect$',wait=wait)
def shade(name): sh('shell','cmd statusbar expand-notifications'); time.sleep(3); look(name); sh('shell','cmd statusbar collapse'); time.sleep(2)
connect('10.0.2.2')
tap('^None$',wait=1); tap('^AI0$',wait=1); tap('^Start streaming$',wait=6)
tap('^Alarms$',wait=4); tap('^Add an alarm$',wait=4)
e=[b for t,b,a in nodes() if a.get('class','').endswith('EditText') and b[1]>1100]; b=e[0]; xy((b[0]+b[2])//2,(b[1]+b[3])//2); typ('1'); tap('^Save$',wait=5); key('BACK') if not find('NOTIFICATION$') else None
tap('^NOTIFICATION$',wait=5); look('alarm-notification')
#--
start(3); tap('^Start recording$',wait=4); sh('shell','input keyevent HOME'); time.sleep(25); shade('shade')
#--
start(4); look('back-recording')
# the board loses its power during the recording
subprocess.run(['pkill','-f','HeadlessBench.dll --board']); time.sleep(8); look('board-gone'); time.sleep(30); look('board-gone-later')
#--
sh('shell','svc wifi disable'); time.sleep(5); look('wifi-off',False); start(4)
tap('^Disconnect$',wait=4); tap('^Scan for devices$',wait=3); shot('scan-mobile-data'); time.sleep(35); look('scan-mobile-data-only')
#--
sh('shell','dumpsys notification --noredact | grep -iE "android.title|android.text=" '); 
