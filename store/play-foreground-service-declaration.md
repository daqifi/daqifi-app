# Play declaration — Foreground service permissions

Play Console → **App content → Foreground service permissions**. Play asks for this because the
manifest requests `FOREGROUND_SERVICE_CONNECTED_DEVICE`. Until it is complete, the app cannot go to
production.

Read from the Console on 2026-11-29. The form has two parts only. There is no free-text field.

## The answers

| Question | Answer |
|---|---|
| What tasks require your app to use the `FOREGROUND_SERVICE_CONNECTED_DEVICE` permission? | Tick **Continuous data transfer to an external device**. Leave *Automotive key* and *Other* clear. |
| Provide a video demonstrating how your app uses the permission | A link to the video below: an unlisted YouTube video, or a Google Drive file that anyone with the link can view. |

## Why this task is the correct one

- The app streams measurement samples from a DAQiFi Nyquist over a TCP connection on Wi-Fi.
- `ForegroundServiceCoordinator` starts `StreamingForegroundService` when a device connects. It
  stops the service when no device stays connected. The user starts this by tapping Connect.
- Without the service, Android closes the TCP socket about 30 s after the app leaves the screen. A
  measurement then stops with no warning. The measurements are in the remarks on
  `StreamingForegroundService`.
- While the service runs, an ongoing notification shows "DAQiFi — Connected to 1 device". A tap on
  it opens the app. On Android 13 and later, the notification is visible only if the user allowed
  notifications. The app asks for `POST_NOTIFICATIONS` at first launch (`MainActivity`). If the
  user denies it, the service still runs, but Android hides its notification from the shade. The
  service still shows in the system's Active apps list (Task Manager), where the user can stop it.

## The video

Play reviewers must see three things: the user starts the task, the task continues while the app is
not on screen, and the notification is visible. Record on a real phone with a real Nyquist.
30–60 s is sufficient. No sound is necessary.

Before you record, make sure that DAQiFi may post notifications (Settings → Apps → DAQiFi →
Notifications → Allowed). If notifications are denied, the notification does not show, and you
cannot do steps 3 and 5.

1. Open DAQiFi. Show the empty Live Graph.
2. Connect to the Nyquist. Turn on some channels and start the stream. Show the traces moving.
3. Pull down the notification shade. Show the "DAQiFi — Connected to 1 device" notification.
4. Go to the home screen. Wait about 20 s, so the time on the clock changes.
5. Tap the notification. The app opens, and the stream is still running: the sample counter has
   increased for the time the app was not on screen.
6. Tap DISCONNECT. Pull down the shade. Show that the notification is gone.

Record with `adb shell screenrecord --time-limit 120 /sdcard/fgs.mp4`, then
`adb pull /sdcard/fgs.mp4`. The Galaxy A16 bench rig can do this.

### The recorded video (2026-11-29)

Recorded on the Galaxy A16 (Android 16) with the 4.0.0 Release build (versionCode 5) and the bench
Nyquist (fw 3.9.1): 1 min 54 s, 1080 × 2340, no sound. It follows steps 1–5 above and ends on the
app's disconnected screen after DISCONNECT. The final notification-shade shot of step 6 was cut,
because every notification in it had to be blurred, so it proved nothing. The sample counter goes
from 1,492 before the app leaves the screen to 18,304 after the user taps the notification. This
shows that the app continued to receive samples while it was not on screen. It does not prove that
no samples were lost: a pause followed by more samples would also increase the counter. The video
does not show sample timestamps.

The video file is not in git (it is binary and holds a phone screen). It was kept beside this file
as `store/play-fgs-declaration-video.mp4`, excluded through `.git/info/exclude`.

Redacted before upload: in the notification shade, every notification below the DAQiFi one is
blurred, and the home-screen weather widget is blurred. Both showed a location. Do not blur the
DAQiFi notification itself, because the reviewer must see it. If you record again, blur the same
areas, or clear the other notifications first.

## After the declaration

- The answer applies to every later release that keeps this permission. Change it only if the
  service type changes.
- If the app adds another foreground service type, Play asks again for that type.
