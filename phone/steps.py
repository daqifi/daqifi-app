print(sh('install','-r','kept/app.apk',t=200)[-80:])
start(20); tap(r"(?i)^don.t allow"); sh('shell','am force-stop '+P); start(12)
def logged(): start(4); tap('^Logged Data$',wait=4)
def msgs(): print([t for t,b,a in nodes() if re.search('(?i)export|saved|no app|could not|ready|spreadsheet',t)])
tap('^Try the demo$',wait=8); tap('^Start recording$',wait=8); tap('^Stop recording, keep',wait=3)
#--
tap('^Alarms$',wait=4); tap('^Add an alarm$',wait=4); shot('editor')
e=[b for t,b,a in nodes() if a.get('class','').endswith('EditText') and b[1]>1100]; print(e)
b=e[0]; xy((b[0]+b[2])//2,(b[1]+b[3])//2); shot('keyboard'); typ('2'); shot('typed'); tap('^Save$',wait=5); look('alarm-saved')
#--
r=[x for x in find('(?i)notif') if x[1][1]>900]; print(r)
if r: b=r[-1][1]; xy((b[0]+b[2])//2,(b[1]+b[3])//2,5); look('notification-on')
tap(r"(?i)^don.t allow",wait=4); look('refused-again')
#--
if r: xy((b[0]+b[2])//2,(b[1]+b[3])//2,5); look('notification-on-2')
#--
sh('shell','am start -a android.settings.APP_NOTIFICATION_SETTINGS --es android.provider.extra.APP_PACKAGE '+P); time.sleep(4); tap('^All DAQiFi notifications',wait=4); look('android-allowed')
start(5); look('back')
r=[x for x in find('(?i)notif') if x[1][1]>900]
if r: b=r[-1][1]; xy((b[0]+b[2])//2,(b[1]+b[3])//2,6); look('notification-on-3')
sh('shell','input keyevent HOME'); time.sleep(15); sh('shell','cmd statusbar expand-notifications'); time.sleep(3); look('shade'); sh('shell','cmd statusbar collapse')
#--
start(5); tap('^Stop streaming$',wait=4)
logged(); tap('^Export$',wait=5); tap('^SAVE$',wait=6); msgs()
#--
logged(); tap('^Export$',wait=5); tap('^SAVE$',wait=6); msgs()
#--
logged(); tap('^Open in spreadsheet$',wait=6); tap('^OPEN IN AN APP$',wait=8); look('open-in-app')
#--
# on its side, and a large font
start(4); sh('shell','settings put system accelerometer_rotation 0; settings put system user_rotation 1'); time.sleep(5); shot('side-logged'); tap('^Live Graph$',wait=3); shot('side-live')
sh('shell','settings put system user_rotation 0; settings put system font_scale 1.3'); time.sleep(6); shot('large-text')
