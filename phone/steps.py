print(sh('install','-r','kept/app.apk',t=200)[-80:])
start(20); tap(r"(?i)^don.t allow"); sh('shell','am force-stop '+P); start(12)
def files(): print(sh('shell','ls -la /sdcard/Download /sdcard/Documents'))
tap('^Try the demo$',wait=8); tap('^Start recording$',wait=8); tap('^Stop recording, keep',wait=3)
#--
tap('^Alarms$',wait=4); look('alarms')
tap('(?i)notification',i=-1,wait=4); look('alarm-notification')
key('BACK'); tap('^Stop streaming$',wait=4)
#--
tap('^Logged Data$',wait=4); tap('^Export$',wait=5); key('BACK',5); look('save-cancelled')
#--
tap('^Export$',wait=5); tap('^SAVE$',wait=6); look('saved'); files()
#--
tap('^Export$',wait=5); tap('^SAVE$',wait=6); look('saved-again'); files()
#--
tap('^Open in spreadsheet$',wait=6); look('spreadsheet-1')
tap('(?i)^open$',i=-1,wait=6); look('spreadsheet-open')
#--
start(4); look('back-from-open')
tap('^Open in spreadsheet$',wait=6); tap('(?i)^save',wait=6); look('spreadsheet-save')
#--
tap('^SAVE$',wait=5); look('spreadsheet-saved'); files()
#--
tap('^Share session$',wait=7); look('share')
#--
tap('(?i)^(Messages|Messaging|Gmail|Bluetooth|Drive)',wait=10); look('shared-to')
#--
start(6); look('back-in-app')
