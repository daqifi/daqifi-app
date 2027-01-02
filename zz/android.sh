#!/bin/bash
# $1 = name, $2 = apk. The stand-in listens on port 9000 of this computer, which the emulator reaches through adb.
N=$1; P=com.daqifi.app; O=out/$N; mkdir -p $O
adb uninstall $P >/dev/null 2>&1; adb install -r "$2" | tail -1
python3 -I zz/standin.py 9000 $O >> $O/log.txt & S=$!
adb reverse tcp:9000 tcp:9000
start() { adb shell am start -n $P/$(adb shell cmd package resolve-activity --brief $P | tail -1 | cut -d/ -f2) >/dev/null; sleep ${1:-25}; }
send() { adb shell am broadcast -n $P/com.daqifi.zz.Errors --es mode $1 >/dev/null; sleep ${2:-8}; }
mark() { echo "---- $*" | tee -a $O/log.txt; adb shell pidof $P; }
adb logcat -c
mark "$N: start"; start 40
mark "android's own crash (am crash)"; adb shell am crash $P; sleep 8; mark "after am crash"; start
mark "crash at the start"; send flag 2; adb shell am force-stop $P; start 15; mark "start after it"; start 25
adb logcat -c
mark "ui"; send ui 10; adb exec-out screencap -p > $O/ui.png; adb logcat -d -t 400 > $O/ui.txt
mark "ui, later"; adb shell input tap 540 1200; sleep 12; adb exec-out screencap -p > $O/ui2.png
I=$(adb shell pidof $P); adb root >/dev/null; sleep 4; adb shell debuggerd -b $I > $O/threads.txt 2>&1; adb logcat -d > $O/all.txt
mark "next start"; adb shell am start -n $P/$(adb shell cmd package resolve-activity --brief $P | tail -1 | cut -d/ -f2); sleep 15; adb exec-out screencap -p > $O/ui3.png
mark "end"; kill $S
echo "===== $N"; cat $O/log.txt
adb logcat -d | grep -iE "TEST|FATAL EXCEPTION|cleartext|sentry" | cut -c1-200 | head -40
