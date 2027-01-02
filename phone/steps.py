print(sh('install','-r','kept2/app.apk',t=200)[-80:])
sh('root'); time.sleep(5)
F=f"/data/data/{P}"
def state(n): print(n, sh('shell',f"find {F} -iname '*ErrorReportsOff*' -o -ipath '*sentry*' | head -20; pidof {P}"))
start(20); tap(r"(?i)^don.t allow"); state('fresh')
tap('^SETTINGS$',wait=4); tap('^Settings$',wait=4) if not find('Send error reports') else None
for _ in range(4):
    if find('Send error reports'): break
    swipe()
swipe(); look('on')
tap('^Send error reports',wait=6); look('off'); state('off')
#--
sh('shell','am force-stop '+P); start(12); state('restarted')
tap('^SETTINGS$',wait=4)
for _ in range(4):
    if find('Send error reports'): break
    swipe()
swipe(); look('off-after-restart')
tap('^Send error reports',wait=6); look('on-again'); state('on again')
print(sh('shell','logcat -d | grep -iE "FATAL|AndroidRuntime|sentry" | tail -15'))
