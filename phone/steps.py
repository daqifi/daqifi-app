print(sh('install','-r','kept/app.apk',t=200)[-80:])
start(20); tap(r"(?i)^don.t allow"); sh('shell','am force-stop '+P); start(12)
def files(): print(sh('shell','ls -la /sdcard/Download /sdcard/Documents | grep Session'))
def logged():
    start(4); tap('^Logged Data$',wait=4)
tap('^Try the demo$',wait=8); tap('^Start recording$',wait=8); tap('^Stop recording, keep',wait=3); tap('^Stop streaming$',wait=4)
#--
logged(); tap('^Export$',wait=5); key('BACK',5); look('save-cancelled')
#--
logged(); tap('^Export$',wait=5); tap('^SAVE$',wait=6); look('saved'); files()
#--
logged(); tap('^Export$',wait=5); tap('^SAVE$',wait=6); files()
#--
logged(); tap('^Open in spreadsheet$',wait=6); look('spreadsheet-1')
tap('(?i)^open$',i=-1,wait=6); look('spreadsheet-open')
#--
start(4); look('back-from-open')
if not find('(?i)^(save|share)( |$)'): tap('^Open in spreadsheet$',wait=6)
tap('(?i)^save',wait=6); look('spreadsheet-save')
#--
tap('^SAVE$',wait=5); look('spreadsheet-saved'); files()
#--
logged(); tap('^Share session$',wait=7); look('share')
#--
tap('(?i)^(Messages|Messaging|Gmail|Bluetooth|Drive)',wait=10); look('shared-to')
#--
start(6); look('back-in-app',False)
#--
# an alarm with notifications, which were refused
tap('^Live Graph$',wait=3); tap('^Start streaming$',wait=6); tap('^Alarms$',wait=4); tap('^Add an alarm$',wait=4); look('alarm-editor')
tap('(?i)^(save|ok|add)$',wait=4); look('alarm-added')
tap('(?i)(as an? |system |phone |Android |show )?notification',i=-1,wait=5); look('alarm-notification')
#--
# the way back: Android's settings
sh('shell','am start -a android.settings.APP_NOTIFICATION_SETTINGS --es android.provider.extra.APP_PACKAGE '+P); time.sleep(4); look('android-notification-settings')
