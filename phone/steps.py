print(sh('install','-r','kept/app.apk',t=200)[-80:])
start(20); tap(r"(?i)^don.t allow"); sh('shell','am force-stop '+P); start(12)
def files(): print(sh('shell','ls -la /sdcard/Download /sdcard/Documents'))
tap('^Try the demo$',wait=8); tap('^Start recording$',wait=8); tap('^Stop recording, keep',wait=3); tap('^Stop streaming$',wait=4)
#--
# the alarm asks for the notification that was refused
tap('^(Alarms|Stop a recording after)',wait=4); look('alarms')
swipe(); look('alarms-below')
tap('(?i)notification',wait=4); look('alarm-notification')
#--
key('BACK'); look('after-alarms',False); tap('^Logged Data$',wait=4); tap('^Export$',wait=5); key('BACK'); key('BACK',4); look('save-cancelled')
#--
tap('^Export$',wait=5); tap('^SAVE$',wait=6); look('saved'); files()
#--
tap('^Export$',wait=5); tap('^SAVE$',wait=6); look('saved-again'); files()
#--
tap('^Open in spreadsheet$',wait=6); look('spreadsheet-1')
tap('(?i)^open',wait=6); look('spreadsheet-open')
#--
key('BACK'); look('back-from-open',False); start(4); tap('^Open in spreadsheet$',wait=6)
tap('(?i)^save',wait=6); look('spreadsheet-save')
#--
tap('^SAVE$',wait=5); look('spreadsheet-saved'); files()
#--
tap('^Share session$',wait=7); look('share')
#--
tap('(?i)^(Gmail|Messages|Messaging|Bluetooth|Drive)',wait=10); look('shared-to'); key('BACK'); key('BACK'); start(5); look('back-in-app')
#--
# the WiFi is off
sh('shell','svc wifi disable; svc data disable'); time.sleep(4); tap('^Live Graph$',wait=3); tap('^Disconnect$',wait=4); tap('^Scan for devices$',wait=40); look('scan-no-network')
tap('(?i)^Open WiFi settings$',wait=5); look('wifi-settings'); start(4)
sh('shell','svc wifi enable; svc data enable'); time.sleep(10)
tap('^Scan for devices$',wait=40); look('scan-nothing')
