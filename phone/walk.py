# A customer's walk through the app in an emulator. Finds things by the text that a screen reader gets.
import subprocess, re, time, base64, html
P='com.daqifi.app'; n=0
def sh(*a, t=40, raw=False):
    try: o=subprocess.run(['adb',*a],capture_output=True,timeout=t).stdout
    except subprocess.TimeoutExpired: return b'' if raw else ''
    return o if raw else o.decode(errors='replace')
def nodes():
    for _ in range(3):
        sh('shell','echo > /sdcard/w.xml; uiautomator dump --compressed /sdcard/w.xml'); x=sh('shell','cat /sdcard/w.xml')
        if '<node' in x: break
    r=[]
    for m in re.finditer(r'<node ([^>]*)>',x):
        a=dict(re.findall(r'([\w-]+)="([^"]*)"',m[1])); b=[int(v) for v in re.findall(r'-?\d+',a['bounds'])]
        r.append((html.unescape(a.get('text') or a.get('content-desc') or ''),b,a))
    return r
def log(s): print(time.strftime('%H:%M:%S'),s,flush=True)
def shot(name):
    global n; n+=1
    open('s.png','wb').write(sh('exec-out','screencap','-p',raw=True))
    subprocess.run(['convert','s.png','-resize',"330x",'-quality','55','s.jpg'])
    print(f'@@{n:02d}-{name} '+base64.b64encode(open('s.jpg','rb').read()).decode(),flush=True)
KNOWN=set()
def look(name, pic=True):
    log('== '+name); seen=set()
    for t,b,a in nodes():
        if re.search('^(NOTIFICATIONS|SETTINGS|HELP|Notifications|Settings|Help|Live Graph|Logged Data|Channels|Profiles)$',t) or re.match('AI\\d+$',t) or t.upper() in seen: continue
        seen.add(t.upper())
        if t: print('   ',a.get('class','').split('.')[-1],'|',t[:170].replace('\n',' / '),'|',b, '' if a.get('enabled')=='true' else '(disabled)','(on)' if a.get('checked')=='true' else '')
    if pic: shot(name)
def find(rx): return [(t,b) for t,b,a in nodes() if t and re.search(rx,t) and b[3]>b[1]]
def tap(rx, i=0, wait=2):
    r=find(rx)
    if not r: log(f'NOT FOUND {rx}'); return False
    t,b=r[i]; sh('shell',f'input tap {(b[0]+b[2])//2} {(b[1]+b[3])//2}'); log(f'tapped {t[:60]!r}'); time.sleep(wait); return True
def xy(x,y,wait=2): sh('shell',f'input tap {x} {y}'); time.sleep(wait)
def typ(s): sh('shell','input text '+s.replace(' ','%s')); time.sleep(1)
def key(k,wait=2): sh('shell','input keyevent '+k); time.sleep(wait)
def swipe(up=True): sh('shell','input swipe 540 1700 540 700 400' if up else 'input swipe 540 700 540 1700 400'); time.sleep(1.5)
def start(wait=15): sh('shell',f'monkey -p {P} -c android.intent.category.LAUNCHER 1'); time.sleep(wait)
import traceback
env=dict(globals())
for part in open('phone/steps.py').read().split('\n#--'):
    try: exec(part,globals())
    except Exception: traceback.print_exc(limit=-1); shot('broken')

