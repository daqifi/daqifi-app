<!-- This page describes the published version, not main. Text about a feature that is not released yet waits in the pull request for the next version. -->

# DAQiFi app user guide

This guide is for the DAQiFi app 4.4.0 and a Nyquist 1. It starts with the first connection and ends with troubleshooting. The app for Windows, Mac and Linux comes first, and [the phone](#the-phone-app) and [the browser](#daqifi-live-in-a-browser) have their own chapters.

You don't need a device to follow most of it. Click **TRY THE DEMO** on Live Graph, and a simulated Nyquist sends you live signals that you can record and export. The pictures show this demo wherever possible.

## Before you connect

### Install the app

On Windows, you can get the app from the [Microsoft Store](https://apps.microsoft.com/detail/XPDL19FRBJTCHB) or with `winget install DAQiFi.DAQiFi`. On a Mac with Homebrew, run `brew install --cask daqifi/tap/daqifi`. Or download the file for your computer from the [newest release](https://github.com/daqifi/daqifi-app/releases/latest). The Microsoft Store can install an older version, and the app then offers the update by itself. [Install DAQiFi](installing.md) has more details.

| Your computer | File | How to install |
| --- | --- | --- |
| Windows, Intel or AMD | `DAQiFi-<version>-win-x64.msi` | Run it. **Install for all users** needs an administrator. **Install just for you** does not. |
| Windows on ARM | `DAQiFi-<version>-win-arm64.msi` | The same. |
| Mac with Apple silicon | `DAQiFi-<version>-osx-arm64.zip` | Unzip it and move DAQiFi to Applications. It needs macOS 14 or later. |
| Mac with an Intel processor | `DAQiFi-<version>-osx-x64.zip` | The same. |
| Linux, x86-64 | `DAQiFi-<version>-linux-x64.AppImage` | Run `chmod +x` on the file, then start it. |

If Windows warns you about the file, look at the publisher. It must be DAQiFi, LLC.

On Linux, your user also needs access to USB serial ports. Run `sudo usermod -aG dialout $USER` once (on Arch, the group is `uucp`), and restart the computer.

The app tells you when there is a new version. The phone app is in the [App Store](https://apps.apple.com/us/app/daqifi/id6841559442) and on [Google Play](https://play.google.com/store/apps/details?id=com.daqifi.app). Both stores still have version 4.0.2, so your phone doesn't have everything that this guide shows.

### Know the connectors

Hold the Nyquist 1 so that you look at it from above, with the power button at the top right.

| Side | Count from | First two terminals | Then |
| --- | --- | --- | --- |
| Left | the top | +5 V, ground | AI0 to AI15, the analog inputs |
| Right | the bottom | +5 V, ground | DIO0 to DIO15, the digital lines |

The analog inputs measure 0 to 5 V. Keep every signal inside that range, and never connect +5 V to ground. They are next to each other.

The app counts from 0. If the labels on your board start at 1, AI0 in the app is the first input on the board.

### Switch it on

Hold the power button for about a second to switch the device on or off. On USB, the white light stays on, and goes out for short moments while the battery charges. On battery it blinks slowly, and a double blink means that the battery is low. The blue light blinks briefly while the device sends data.

## Connect for the first time

![Live Graph before a device is connected](images/user-guide/start-desktop.png)

### Over USB

USB is the easiest way to start, and you need it for SD card recordings and firmware updates.

1. Connect the device with a USB cable that carries data. Some cables only charge.
2. On **Live Graph**, click **CONNECT A DEVICE**, and open the **USB** tab.
3. Click your Nyquist, then **CONNECT**.

![The USB tab with one Nyquist](images/user-guide/connect-usb.png)

If the list stays empty but you know the port, type it on the **Manual USB** tab, for example `COM3` or `/dev/ttyACM0`.

### Over WiFi

The computer and the device must be on the same network, and the device needs one on the 2.4 GHz band. A Nyquist without WiFi settings makes its own network, with a name that starts with `DAQiFi`. Join that network on your computer. Then click **CONNECT A DEVICE**, choose the device on the **WiFi** tab, and click **CONNECT**.

If a scan can't find the device but you know its address, type it on the **Manual WiFi** tab. Windows can ask if the app may use the network when you scan for the first time. Allow it, because the scan can't find anything otherwise.

### Put the device on your own WiFi

1. Connect over USB. Over the device's own network it works too, but the connection ends when the settings change.
2. On the **Devices** tab, click the gear of the device and go to **NETWORK**.
3. Set **MODE** to **Existing Network**, choose the security, and enter the name of your network and its password. A password has at least 8 characters.
4. Click **APPLY NETWORK SETTINGS**. Then join the same network with your computer and scan again.

To go back to the device's own network, choose **Self Hosted** and give it a name and a password.

![The settings of a device](images/user-guide/device.png)

### The settings of a device

The same panel shows the serial number and the firmware, and lets you name the device. The name is saved on the device, so everyone who connects sees it. Stop the stream before you change it.

**FREQUENCY** is how many samples the device takes per second from each channel. **UPDATE**, under **FIRMWARE**, installs the newest firmware. If you have it already, the app says that the firmware is up to date and offers to install it again. This works over USB only. Leave the cable in until the app says that it is finished.

You can connect several devices at once. Click **+ ADD DEVICE** on the Devices tab for each one. **START** then starts all of them together.

## Choose your channels

Open the **Channels** tab and click each input that you want to use. **SELECT ALL** and **CLEAR ALL** save clicks. A channel shows its live value while the device streams.

![Three of sixteen analog inputs are active](images/user-guide/channels.png)

The app remembers which inputs were on for each device. When you connect the same device again, they come on again, and a notice on **Live Graph** says how many. Click **START CLEAN** in it to turn them all off. With an active profile, the profile decides which inputs are on.

The gear of a channel opens its name, its color and its scaling. Good names help later, because they are in the recording and in the exported file.

### Show a sensor in its own unit

A pressure sensor gives you volts, and you want bar. The app can do that calculation for you.

1. Open the gear of the channel and click **SET UP A SENSOR**.
2. Choose the type. The app knows 4-20 mA transmitters, NTC thermistors, the LM35 and TMP36, Hall current sensors, shunts and voltage dividers.
3. Enter the numbers from the data sheet, check the value beside **Now**, and click **USE**.

For any other sensor whose output is a straight line, choose **Two known points**. Say a sensor gives 1 V at 0 °C and 3 V at 100 °C. Enter those four numbers and the unit, and the app writes the formula `x * 50 - 50` for you. If you don't have a data sheet, bring the sensor to a known value and click **MEASURE** to take the voltage from the input.

![Setting up a sensor with two known points](images/user-guide/sensor.png)

You can also write the formula yourself in **SCALING**, where `x` is the voltage. Scaling can't change while a recording runs.

Each input of a Nyquist 1 has about 20 kΩ to ground. That lowers the voltage of a sensor with a high resistance, such as a thermistor. The sensor setup corrects for it, but a formula that you write yourself has to include it.

### Digital lines

A digital line is an input until you change it. In its gear, choose **OUTPUT** to switch it **LOW** or **HIGH**, or turn on **PWM OUTPUT** for a pulse with a duty cycle of 1 to 100 %. The PWM frequency is the same for all lines of the device. It goes up to 50,000 Hz, and the lowest value, which depends on the firmware, stands below its box. Check what is wired to a line before you make it an output. If the app shows **UNKNOWN** for an output after you connect, the device did not say which level it drives. Choose one to set it.

## Watch the signals live

Click **START** on **Live Graph**. This is a preview: it draws the signals and records nothing until you turn on **REC**.

![Three signals on Live Graph](images/user-guide/live-graph.png)

The buttons above the graph pause it, zoom in time and in height, reset the zoom, and save the graph as a picture. While it is paused, the device keeps sending. Click **Paused** to follow the signal again.

### Alarms

An alarm tells you when a signal goes past a level. Click **+** beside **ALARMS**, choose the channel, and give the level. When it happens, a notice comes over the graph and stays until you close it. It says how far the signal went and how many times. The bell at the top right has the same notice on every tab.

If a noisy signal sets the alarm off again and again, use the **HYSTERESIS** box. It is how far the value must come back before the alarm ends.

An alarm can also switch a digital output, for example to start a fan while a motor is too hot.

1. In **Channels**, open the gear of the digital line and choose **OUTPUT**.
2. In the form of the alarm, choose that line under **SWITCH**, and the level it gets during the alarm under **TO**.
3. Under **AFTER THE ALARM**, choose if the line switches back or keeps its level.
4. Under **NO SIGNAL**, choose the level for the time when the stream stops or no samples come for 5 seconds.

![An alarm that sets DIO3 to HIGH](images/user-guide/alarm-output.png)

Tick **Start a recording** to record each time the alarm goes off. An alarm works only while the app streams. If the connection breaks or the app crashes, the device keeps the last level. When a device stops answering while an alarm controls its output, the app can't switch the output back. It then shows **UNKNOWN** for the output, and a notice says which level it possibly still has, for example "DIO4 is possibly still HIGH". Check what is connected to that output. Do not use an alarm where a failure can hurt somebody.

Keep at least one input of a device on when an alarm switches its output. Without one, the app notices a power cut only after **STOP**, when it asks the device for the level. If no answer comes, the output shows **UNKNOWN**, and the notice follows after some seconds.

### Math channels

Click **+** beside **MATH** to draw a result of several channels, for example `AI0 - AI1` for the difference or `AI0 * AI1 / 50` for the power in a 50 Ω load. For a sensor that gives pulses, `freq(AI0, 1, 2)` is their frequency in Hz. The app computes math channels live. A recording has the channels they are made from, and not the result.

![A math channel in yellow, and an alarm below it](images/user-guide/math-alarm.png)

## Record

### Record to the computer

1. Choose the channels, and the frequency in [the settings of the device](#the-settings-of-a-device).
2. Click **START** and look at the signals.
3. Turn on **REC** at the top right. Turn it off to end the recording.

The app says how many samples it saved, and **OPEN IN LOGGED DATA** takes you to them. The preview that you started goes on until you click **STOP**.

![A recording with a marker](images/user-guide/recording.png)

Click the flag beside **REC** to mark a moment while you record, such as when you switched on a pump. You can name the marker afterwards.

With several devices connected, one recording holds them all. They normally start within a fraction of a second of each other, but a device that answers slowly can start later. Each device keeps time with its own clock, so in a long recording their times slowly move apart. Two Nyquists in our test were 9 milliseconds apart after 30 minutes, which would be about 0.4 seconds in a day.

### Record without watching

The clock beside **REC** has two settings. **STOP A RECORDING AFTER** gives each recording a length in seconds, minutes or hours. **Start at an alarm** waits for an alarm, and then starts to record. If you set both, each new alarm makes one more recording, so you can leave a test alone overnight.

![The recording plan](images/user-guide/plan.png)

You need at least one alarm for this, and the stream has to run. About the first 0.1 seconds after the alarm are not in the recording. The plan is off again the next time you start the app. To record at the same alarm every time, tick **Start a recording** in the alarm. When you turn **REC** off yourself, no alarm starts a recording again until the next **START**.

### Record to the SD card

The device can write to its own SD card, without the computer. You need a card formatted as FAT32 and a USB connection. Many large cards are sold as exFAT, which the device can't read. If the device refuses your card, put it in a computer and look at its format. If it is not FAT32, copy the files on it to the computer and check that the copies open. Only then format the card as FAT32, because formatting erases everything on it.

With firmware 3.10.0, a recording on the card can miss samples, be split into several files or be empty while the device's WiFi is set to join a network, even if it is not connected. Record to the computer, or set the device to its own WiFi network (**Self Hosted**) first.

1. On the **Devices** tab, open the gear of the device and choose **LOG TO DEVICE**.
2. Leave **DATA FORMAT** on **Binary**, which makes the smallest files, unless you want to read the card in another program.
3. Go to **Live Graph** and turn on **REC**. There is no live picture in this mode.
4. Turn **REC** off to end the recording.

![A device that logs to its SD card](images/user-guide/sd-logging.png)

To get the recordings, connect over USB and open **Logged Data**, then **DAQiFi SD CARD**. **IMPORT** brings one into the app, **IMPORT ALL** brings all that the app doesn't have yet, and **CSV** saves one as a file. If the device split a recording into several files, the app names the ones that are left. A long import shows how far it is. If you cancel it, nothing of that recording stays in the app, and the card keeps its file. **IMPORT ALL** stops when the disk of your computer is full, and names the file where it stopped.

Copy your recordings off the card regularly. Before you delete one from the card, the app says if it has all of it or only a part, or that it doesn't show it as imported. In the list of the card, the mark **PARTIAL IMPORT** means that the app has only a part. Keep that file on the card. **IMPORT ALL** skips it. A recording marked **PARTIAL IMPORT** in **Logged Data** is not complete, so keep its original file. Point at the mark to see what is missing.

The card holds the readings of the inputs, not the scaling of your sensors. The app that started the recording remembers the scaling, so import on the same computer. On another computer, or if a different app started the recording, you can get volts instead of the sensor's values. The app doesn't bring back the units in either case. Values marked "raw counts" are the numbers of the converter, and neither volts nor the sensor's values. Read the notice after the import, and check the values before you use them.

![Recordings on the SD card](images/user-guide/sd-list.png)

The device can go on recording without the app. Press **DISCONNECT** while it records, and the app asks what you want. **Keep recording** leaves the recording running if the device has a battery or its own power supply. To stop it later, connect again and take over. **Stop and disconnect** ends it now.

After the recording, the app tells you if a part of it did not reach the card, and about how much. If this happens again, record to the computer.

**START LIVE PREVIEW** on Live Graph sets the device back to **STREAM TO APP**.

## Look at a recording

**Logged Data** has all your recordings. Click one to plot it. The strip below the plot shows the whole recording, and you can drag its edges to look at a part. **VISIBLE RANGE** has the lowest, highest and mean values of what you see.

![A recording with two markers](images/user-guide/logged-data.png)

The flag above the plot lists the markers. You can name them, jump to one, add more, or copy the list into a spreadsheet.

The icons at the right of each recording open its details, open it in a spreadsheet, export it and delete it. **IMPORT FILE** opens a CSV file that this app exported, a CSV file from [DAQiFi Live](#daqifi-live-in-a-browser), or a recording from an SD card. Leave the name of a file from DAQiFi Live as it is, because the app reads the start time from it. If samples were lost in the browser, the app says how many. **DELETE ALL** can't be undone, but the app asks first.

### Compare two recordings

Did the new pump change anything? Put the recording from before under the one from after.

1. Click the newer recording to open it.
2. Click the first icon in the row of the other one, **Compare**. Its lines appear pale under the open recording.
3. If the same event is at another time in the two, click the magnet. The app looks for the shift that puts the two on top of each other. You can also type the seconds under **SHIFT**.

![Two recordings, lined up at the moment when DIO0 goes high](images/user-guide/compare.png)

In **VISIBLE RANGE**, each channel gets a second line with its change: the open recording minus the other one, for the time that both have. In the picture, the highest value of AI0 is 441 mV higher than before. To line up one event of a long recording, zoom in on it first. The small cross beside the magnet ends the comparison.

The app finds the same channel in both by its name, or by its input if you gave it another name in between. It leaves out a channel that has another unit, and says which one.

### Open a recording in Excel

Click the table icon of a recording. The app writes an Excel workbook and opens it in the program that your computer has for it, such as Excel, LibreOffice or Numbers. The time is a real date, and each channel has its own column. The last sheet has the start, the length, and the lowest, highest and average value of each channel.

For Google Sheets, upload the file there with **File** and **Import**. A sheet holds about a million rows, and a longer recording goes on in the next sheet. If a recording is too long for a workbook, the app offers an average.

### Export

Click the export icon of a recording, and choose the type of the file.

![The export window](images/user-guide/export.png)

An **Excel workbook** is the same file that the table icon makes, in a folder that you choose. It is the better choice for Excel, because its times are real dates. A **CSV file** opens in Python, MATLAB and most other programs. It has one row for each moment and one column for each channel, with the unit in the header:

```
Time,AI0 (bar),AI1 (V)
```

You can export every sample or the average of several, with the time of day or the time since the start. If your spreadsheet puts a CSV file into one column, change the **CSV DELIMITER** in **Settings** to a semicolon.

A **Web page** is one file that anybody can open in a browser, without the app and without internet. The reader can zoom, measure and save the CSV from it. The app adds the name and the serial number of your device only if you tick the box. The name of the recording and the names of the channels are always in the file, so look at them before you share it, and rename any that tell too much.

![A recording as a web page](images/user-guide/web-page.png)

Four more types are for programs that analyze data. They are quicker to open than a CSV file, and they keep the units, the time zone and the name and serial number of the device:

| File type | For | How to open it |
| --- | --- | --- |
| **HDF5** (.h5) | Python, and many other programs | `h5py.File("run.h5")["AI0"][:]` |
| **MATLAB** (.mat) | MATLAB, GNU Octave | `load("run.mat"); plot(time, AI0)` |
| **Parquet** (.parquet) | pandas, R, DuckDB, Spark | `pandas.read_parquet("run.parquet")` |
| **TDMS** (.tdms) | LabVIEW, DIAdem | Open the file in DIAdem, or use **TDMS Read** in LabVIEW |

The channels have the names that you gave them. In all four, the time since the start is there in seconds: the column is `seconds` in a Parquet file, and `time` in the others. For a long recording, HDF5 makes the smallest file.

**EXPORT ALL** makes one file per recording in a folder that you choose, all of the same type. With Excel workbooks, it leaves out a recording that is too long for a workbook, and says which one.

## Signal lab

The button with the curve, above the graph, opens the signal lab. It works on the live signal and on a recording. The signal lab, math channels and alarms are in beta.

| Your question | Tool |
| --- | --- |
| Which frequencies are in the signal? Is there hum at 50 or 60 Hz? | **SPECTRUM** |
| How strong is the vibration from 10 to 100 Hz? | **BANDS**, in a recording |
| Does this peak grow, and was it there last month? | **PEAKS**, in a recording |
| How much noise is there? What are the mean and the RMS value? | **HISTOGRAM** |
| What did the signal do at the moment it crossed a level? | **CAPTURE** |
| How long is it from here to there? | Cursors, the button with the ruler |
| When was the signal past a limit, and for how long? | **LIMITS**, in a recording |
| Does this recording pass? | **TEST**, in a recording |

In a narrow window, the names of the tools are not there. Choose the tool from the list with its icon, beside the channel. With several devices connected, the list of channels names the device after each channel.

### Spectrum

The list at the right has the largest peaks. In the picture, the signal has its main frequency at 29.5 Hz, two harmonics of it, and one more tone at 180 Hz.

![The spectrum of a live signal](images/user-guide/spectrum.png)

**THD** says how strong the harmonics are, and **SNR** how far the signal is above the noise. **TIME** shows how the frequencies change, in a recording from its start to its end. With **FROM** and **TO** in the settings you see only a part of the frequencies, which helps with two tones that are near to each other.

The spectrum shows frequencies up to half of your sample rate. A faster signal appears at a wrong, lower place. If you doubt a peak, change the rate: a real one stays where it is.

### Bands

A machine makes many frequencies that come and go. A band puts the ones that are near to each other into one number, which is easier to follow.

Open a recording, then the signal lab, then **BANDS**. Each bar is the mean level of one band, and the white line above it is the highest. Click a bar to see how that band changes with time. The settings have octaves, third-octaves and **My bands**, where you write your own, such as `10-100; 100-400`. **EXPORT CSV** is there too.

![The vibration of a pump in third-octaves](images/user-guide/bands.png)

**LINEAR** shows the RMS value in the unit of the channel. For **dB**, the settings say which value is 0 dB. This is not a certified sound level meter.

### Peaks

A peak that grows from month to month can be the first sign of a loose part or a worn bearing. Record the machine now and again, at the same speed and load and with the sensor at the same place.

1. Open the newer recording, then the signal lab, then **PEAKS**. Each line is the frequency of one peak, and the table has the strongest first. **THERE** is how much of the time the peak is there.
2. Click **Compare** in the row of the older recording.
3. Look at **CHANGE**. With +6 dB, a peak is twice as high as before. **new** means that the older recording doesn't have it, and **gone** that only the older one has it.

![The peaks of a pump, compared with a month before](images/user-guide/peaks.png)

In the picture, the peak at 29.5 Hz is twice as high as in December, and the one at 118 Hz is new. The lower graph shows that it grows during the recording. The app shows what changed, and doesn't know if that is bad for your machine.

### Capture

A capture works like the trigger of an oscilloscope. The app chooses a level, and you can drag the line to another one. Click the bookmark and **KEEP** to keep a capture, or **CSV** to save it.

![A capture of a repeating signal](images/user-guide/capture.png)

### Cursors

Click the ruler, and drag the two lines. The table shows the time between them, and for each channel the value at both, the difference, the mean, the RMS value and the peak-to-peak value. The live graph pauses while you measure.

![Two cursors on the live graph](images/user-guide/cursors.png)

### Test a recording against limits

1. Open a recording in **Logged Data**, then the signal lab, then **TEST**.
2. Choose a channel and click **ADD LIMIT**.
3. Enter the lowest value, the highest value or both, and press Enter.

The test says **PASS** or **FAIL**, and when the signal first went past a limit. One sample outside is a fail. **INCOMPLETE** means that something could not be checked, for example because the channel is not in this recording. **SAVE REPORT** makes a PDF. The app keeps your limits and offers them for the next recording.

![A recording that fails its test](images/user-guide/test.png)

The [signal lab guide](signal-lab-guide.md) explains every tool in more detail.

## Profiles

A profile remembers which channels are on and at which rate. Make one for each setup that you use again.

Stop the stream, open **Profiles**, and click **+ ADD PROFILE**. **SAVE CURRENT SETTINGS** takes what you have now, or you choose the channels yourself and click **SAVE PROFILE**. Click a profile to use it. Its gear lets you change, copy or delete it. **DEACTIVATE** turns off the channels of the profile, and doesn't bring back the ones you had before.

### Use a ready-made setup

The app has setups for a freezer monitor, a thermocouple logger, a water flow meter and a vibration monitor. A setup brings the inputs with their names and units, the rate, the alarms and the math channels.

1. Stop the stream, open **Profiles**, and click **READY-MADE SETUPS**.
2. Choose one, and wire the sensors as it says under **WIRING**.
3. Leave out the inputs that you don't need, change the levels of the alarms, and choose °C or °F.
4. Read **WHAT CHANGES**, then click **SET UP THE BOARD**.
5. Click **START** on **Live Graph**, and compare each value with a second instrument before you rely on it.

![The setup for a freezer monitor](images/user-guide/setup.png)

A setup doesn't switch any output on. It turns off your own alarms on the same inputs, because those inputs then show other values. They stay in the list, so you can turn them on again. When you go back to your own profile, the page says which alarms are still off.

To make your own, set up the channels and alarms as you like them, open **READY-MADE SETUPS** again and click **SAVE YOUR OWN**. What an alarm switches or records is not saved in it. **SHARE AS A FILE** gives you a file for somebody else, who opens it with **OPEN A SETUP FILE**. There is no serial number in it.

## Let an AI assistant run a test

This is in beta, and on a computer only. Claude, or another assistant that can use MCP servers, can work in the app for you: "Record the pump for 30 seconds, switch DIO0 on after 10, and tell me if it stays below 3.5 V." You see each step in the app, and the assistant explains the recording.

1. Open **SETTINGS**, go to **AI ASSISTANT** and turn on **LET AN ASSISTANT CONNECT**.
2. Connect your assistant one time. For Claude Code, click **COPY COMMAND** and run it in a terminal. For Claude Desktop and others, click **COPY SETTINGS** and put the text in the file with the MCP servers of the assistant. Then restart the assistant.
3. Keep the app open, and ask the assistant. Without a device, ask it to connect the demo board.

![Claude asks if it can run a test that switches an output](images/user-guide/assistant-question.png)

- While an assistant is connected, a bar at the top shows its name and what it does. **STOP** ends what it started, sets the outputs that it switched to the level that the question showed, saves the recording and turns the access off. The bar stays until a test that you allowed ends, also when the assistant closes before that.
- The app reads each output back from the device. If the device does not confirm a level, for example because the cable is out, the app says which output is possibly still on, and the test is **INCOMPLETE**. Over WiFi an output can switch more than a second after the time that you asked for. The assistant gets the time at which the output really switched.
- The app asks you before the assistant switches an output, deletes something, replaces a name that you gave, or ends a recording that you started. If nobody answers for two minutes, nothing happens.
- It can't update the firmware, change the WiFi settings or make an input an output. Set the direction of the pin yourself on **Channels** first.
- DAQiFi has no AI of its own and sends nothing by itself. What the assistant reads from your recordings goes to the service behind that assistant.

To work with a device without the app, use [the MCP server of DAQiFi Core](https://github.com/daqifi/daqifi-core/tree/main/src/Daqifi.Mcp).

## Make a backup, or move to another computer

Your recordings, settings, profiles and alarms are all in one folder. Open **Settings**, go to **YOUR DATA** and click **SHOW DATA FOLDER**. For a backup, close every DAQiFi window and copy the whole folder.

To move to another computer:

1. Install the same or a newer version of DAQiFi there, start it once, and click **SHOW DATA FOLDER**.
2. Close every DAQiFi window on both computers.
3. On the other computer, rename the data folder.
4. Put the whole copy in its place, with the name that the folder had before. Do not merge the two folders.
5. Start DAQiFi and check your recordings. Keep the renamed folder until then.

## The phone app

The phone app connects over WiFi. An Android phone can also use a USB-C cable with an OTG adapter: tap **CONNECT VIA USB (OTG)**. An iPhone or iPad can't connect over USB.

This chapter shows version 4.4.0. The stores still have 4.0.2, which connects, streams, records and exports to CSV. It doesn't have the demo, the sensor setup, alarms, the signal lab, a length for recordings, file types other than CSV, the comparison, ready-made setups or several devices at once. The app shows its version at the top of the start page.

1. Switch the Nyquist on.
2. In the WiFi settings of the phone, join the network that starts with `DAQiFi`. If the device is on your own WiFi already, join that one.
3. Open the app and tap **SCAN FOR DEVICES**. On an iPhone or iPad, allow the app to find devices on the local network.
4. Tap **CONNECT** beside your Nyquist, then **START STREAMING**.

![The start page, and a recording that runs](images/user-guide/phone-live.png)

At the first start, Android asks if DAQiFi may send notifications. You can stream and record without them. With them, an alarm can reach you while another app is open, and the phone tells you when a recording in the background stops because the connection was lost. To allow them later, open the Android settings, then DAQiFi, then **Notifications**.

Before you start, you can choose the channels and the rate on the same page. Tap **REC** below the graph to start and stop a recording. The switch **Record in this app** records from the first sample, and the clock beside it sets a length or waits for an alarm. The bell opens the alarms, and the button with the curve opens the signal lab. Math channels are on the graph too. Under the bell is a list of them, and a tap on one hides or shows it. The phone app cannot make or change one yet, but a ready-made setup can bring one. The setups are under **Profiles**, as on the computer.

![A ready-made setup on the phone, and the list with its math channel](images/user-guide/phone-setup.png)

Your recordings are in **Logged Data**. Tap one to see it, or tap **EXPORT** and choose the type of file: CSV, HDF5, MATLAB, Parquet or TDMS. The table icon makes an Excel workbook. On Android, the app then asks if you want to open, save or share it. On an iPhone or iPad, you choose that in the share menu.

To compare two recordings, open one, tap the icon with the two halves beside **CLOSE**, and choose the other one. The sensor setup is under **Channels**, as on the computer, and an alarm can switch an output here too.

![A recording on the phone, and an alarm](images/user-guide/phone-more.png)

### Several devices on one phone

With a device connected, stop the stream and tap **ADD DEVICE** below the list of channels. Connect the second one in the same way. Both have to be on the same WiFi network, or one of them on USB with an Android phone.

![Choosing the channels of the second device, and a recording of both](images/user-guide/phone-two.png)

The buttons with the names choose which device you set up, and each one keeps its own channels and rate. **START STREAMING** and **REC** work on all of them, and one recording holds them all. If one device does not start or drops out, the others go on. A notice names it, and a tap on the notice shows the reason. After **STOP STREAMING**, the app says again which device is not in the recording.

### Only on a computer

Markers during a recording, the web page export and firmware updates are only in the app for computers. Logging to the SD card works with one connected device, over USB.

## DAQiFi Live in a browser

[live.daqifi.com](https://live.daqifi.com/) shows and records signals without an installation. Use it for a quick look, or on a computer where you can't install programs. It needs a Nyquist 1 on USB and Chrome or Edge on a computer. **Start the demo** works without a device.

1. Close the DAQiFi app, because only one program can use the device over USB.
2. Click **Connect a board** and choose the Nyquist in the browser's list.
3. Choose the inputs at the left and the rate at the top, and click **Start**. This also starts the recording.
4. Click **Stop**, then **Save CSV**.

![DAQiFi Live with its simulated signals](images/user-guide/live-site.png)

The recording is only in this browser tab until you save it. The bottom line shows its length, how many samples were lost, and how much time is left.

If the device is recording to its SD card or streaming over WiFi, the page asks before it stops that.

## Troubleshooting

### The computer doesn't find the device on USB

Is the white light on? If not, hold the power button for about a second. Then try another cable, because many cables only charge, and another port. Close other programs that use the device, such as DAQiFi Live in a browser. If another program has the port, the app names it. On Linux, check that your user is in the `dialout` group.

### The app doesn't find the device on WiFi

- Check that the computer or phone is on the same network as the device. A phone can go back to another network by itself when the network of the device has no internet.
- The device can't see networks on the 5 GHz band. If yours has separate names for the two bands, use the 2.4 GHz one for the device.
- Networks for guests often keep devices apart. Use another network, or the device's own.
- On Windows, the firewall must let the app receive UDP on port 30303. If you clicked "Cancel" when Windows asked, allow the app in the Windows firewall settings.
- On an iPhone, iPad or Mac, check that DAQiFi may use the local network in the privacy settings.
- Connect over USB and open the settings of the device. **NETWORK** shows its WiFi settings.

### The app finds the device but can't connect

Wait a few seconds and try again. If that doesn't help, switch the device off and on, wait 30 seconds, and connect again. After a program crashed while it used the device over USB, WiFi can fail for up to 2 minutes. Connecting once over USB ends that sooner.

If the app says that another program gets data from the device, somebody else uses it. If you take over, their stream or recording ends. The other program can also be this app: if it uses the same device over USB already, a second connection over WiFi ends your own recording. The question then names the device that the app uses.

### The connection was lost during a recording

Look in **Logged Data** for the part up to that moment. The notice in the app says if it was saved.

If a USB cable came out, plug it in again and wait until the app says that the device is connected again. On WiFi, bring the device nearer to the access point, and connect again from the **Devices** tab. Then click **START**, and turn on **REC** to begin a new recording. **START** alone shows the signals and records nothing.

If other devices are still recording, the one that came back does not join them. It takes part again after the next **STOP** and **START**.

For a long recording, use USB.

With several devices, one can come back while the others still run. The app then says that it is connected again but sends no data in this run. Click **STOP** and then **START** to get its data.

### The recording is not being saved

The app tells you when it can't write to its database, and since when. Keep the app open, because the samples since then are only in memory. Make sure that the disk has free space and is connected. The app tries again by itself, and then saves those samples too.

### Samples are missing

Use a lower rate or fewer channels, and USB instead of WiFi.

### A sensor shows the wrong value

Measure the voltage at the input with a multimeter and compare it with the channel without scaling. If the two agree, the wiring is good and the numbers in the sensor setup are wrong. If not, check the ground: the sensor and the device need a common one.

A thermistor with a broken wire shows a temperature far too cold, or no value. An alarm for "too hot" stays silent then, so add one for "too cold" as well. A 4-20 mA transmitter with a broken wire reads as 0 mA. If 4 mA is 0 bar and 20 mA is 100 bar, that is -25 bar, so an alarm below 0 bar finds it.

### The device refuses the SD card

Put the card in a computer and look at its format. The device needs FAT32. If the card has another format, copy its files to the computer and check the copies, and then format it as FAT32. Formatting erases everything on the card. If it is FAT32 already, make sure that it has free space, or try a different card.

### The channels or the scaling can't be changed

Stop the recording first. Profiles also need the stream to be stopped.

### Get help

**Help** in the app opens the [support page](https://www.daqifi.com/support). Tell us the firmware of the device (on the **Devices** tab) and what you did just before the problem.

Send us the app log too. It says what the app did, and which version and system it ran on. On a computer, open **Settings**, click **SAVE APP LOG…** and choose where to save the zip file. On a phone, open **Settings** and tap **Share app logs**. Saving the log sends nothing. It can contain the names of your devices, files and networks.
