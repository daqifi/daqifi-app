print(sh('install','-r','kept2/app.apk',t=200)[-80:])
start(20); tap(r"(?i)^don.t allow"); sh('shell','am force-stop '+P); start(12)
tap('^Try the demo$',wait=8)
tap('^Alarms and math channels$',wait=4); look('flyout',False); tap('^Add an alarm$',wait=4)
e=[b for t,b,a in nodes() if a.get('class','').endswith('EditText') and b[1]>1100]
b=e[0]; xy((b[0]+b[2])//2,(b[1]+b[3])//2); typ('2'); tap('^Save$',wait=5); look('alarm-saved')
tap('^NOTIFICATION$',wait=5); look('system-question')
tap(r"(?i)^don.t allow",wait=4); look('refused')
#--
tap('(?i)^Open settings$',wait=6); look('android-settings'); print(sh('shell','dumpsys activity activities | grep -i topResumedActivity'))
tap('^All DAQiFi notifications',wait=4); look('android-allowed')
key('BACK',wait=5); look('back-in-app')
#--
if not find('^NOTIFICATION$'): tap('^Alarms and math channels$',wait=4)
tap('^NOTIFICATION$',wait=6); look('notification-on')
sh('shell','settings put system font_scale 1.3'); time.sleep(6); look('large-text')
