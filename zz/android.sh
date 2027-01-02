#!/bin/bash
# $1 = name, $2 = apk. The stand-in listens on port 9000 of this computer, which the emulator reaches through adb.
N=$1; P=com.daqifi.app; O=out/$N; mkdir -p $O
adb uninstall $P >/dev/null 2>&1; adb install -r "$2" | tail -1
python3 -I zz/standin.py 9000 $O >> $O/log.txt & S=$!
adb reverse tcp:9000 tcp:9000
start() { adb shell am start -n $P/$(adb shell cmd package resolve-activity --brief $P | tail -1 | cut -d/ -f2) >/dev/null; sleep ${1:-25}; }
send() { adb shell am broadcast -n $P/com.daqifi.zz.Errors --es mode $1 >/dev/null; sleep ${2:-8}; }
mark() { echo "---- $*" | tee -a $O/log.txt; adb shell pidof $P; }
F() { adb shell dumpsys window | grep -iE "mCurrentFocus|Application Error|keeps stopping" | sort -u | head -4; }
mark "$N: start"; start 40
mark "ui as the first crash"; send ui 10; F; mark "start"; start
mark "ui as the second crash"; send ui 10; F; mark "later"; F
adb shell settings put global hide_error_dialogs 1; adb shell am force-stop $P
mark "start, without dialogs"; start; mark "ui"; send ui 10; F; mark "start"; start
mark "crash at the start"; send flag 2; adb shell am force-stop $P; start 15; mark "start after it"; start 25
mark "end"; kill $S
echo "===== $N"; cat $O/log.txt
adb logcat -d | grep -iE "TEST|FATAL EXCEPTION|cleartext|sentry" | cut -c1-200 | head -40
