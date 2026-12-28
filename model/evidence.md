# What the code does today

This table compares the rules in [slices/](slices/) with `main` on 2026-12-24 (`85a80bb3d`). The pull requests that it names are merged since then, but the rows and
findings were not compared with the code again. It is apart from the slices, so a new test or a
fix changes this file only, and never the text that a person approved.

"Yes" needs a test. CI checks that each test named here exists. It cannot check that the test proves the rule. I read the code for each
"Partly" and "No". Nothing here was tried on a board.

| Rule | Kept on `main`? | Tests, and what is missing |
| --- | --- | --- |
| INV-CON-1 | No | A connect sends a stop first and asks nobody. The question is decided and in work. [#1609](https://github.com/daqifi/daqifi-app/pull/1609) (merged since) asks the board at a start, and not at a connect. [daqifi-core#1379](https://github.com/daqifi/daqifi-core/pull/1379) (merged since) lets Core answer who uses it. |
| INV-CON-2 | No | WiFi: [#1604](https://github.com/daqifi/daqifi-app/pull/1604) (merged since) corrects the hidden reconnect. USB: a cable that comes back ends a log that still runs, see question 2 of the slice. |
| INV-CON-3 | Partly | Kept when the serial number is known before the connect. Finding 1 is the other case. `ConnectionManagerConnectResultTests.A_duplicate_only_visible_after_connecting_is_reported_as_already_connected` looks at the answer to the person, and not at what the board got. |
| INV-CON-4 | Partly | The phone keeps the old connection (no test). The computer does not: finding 2. |
| INV-CON-5 | Partly | `ConnectionDialogSerialConnectErrorTests.A_port_held_by_another_program_names_that_program`, `SerialPortHolderCheckTests.A_held_port_stops_the_connect_with_the_holders_name`, `ConnectionDialogConnectFeedbackTests.A_board_that_accepts_and_closes_at_once_shows_the_message`. The phone still blames the network: [#1587](https://github.com/daqifi/daqifi-app/pull/1587) (merged since). |
| INV-CON-6 | Partly | `WifiIdentityTests.A_board_that_cannot_confirm_the_selected_serial_gets_only_questions`, `UsbReplugReconnectorTests.A_different_board_on_the_port_is_not_connected`. A USB row of the connect window does not pass the serial number that the person saw. |
| INV-CON-7 | Partly | `ConnectionManagerTeardownTests.A_device_whose_transport_died_before_it_was_accepted_is_not_added`, `ConnectionManagerTeardownTests.A_second_report_for_the_same_drop_does_nothing`, `LostDuringDisconnectTests.A_drop_while_the_manager_disconnects_the_device_is_not_reported_as_an_unplug`. Phone: [#1546](https://github.com/daqifi/daqifi-app/pull/1546) and [#1520](https://github.com/daqifi/daqifi-app/pull/1520) (merged since). |
| INV-CON-8 | Partly | `ReconnectChannelSetTests.A_board_that_dropped_gets_its_active_channels_back`, `ReconnectChannelSetTests.A_different_board_starts_with_no_active_channel`. Not after a failed update: [#1511](https://github.com/daqifi/daqifi-app/pull/1511) (merged since). No test says that it never starts a stream. |
| INV-REC-1 | Yes | `StartOffUiThreadTests.Record_from_idle_saves_its_session_on_another_thread_before_any_device_starts`, `MobileShellRecordTests.A_recording_opens_before_the_device_streams_and_covers_every_streamed_channel`, `LoggingRunTests.ARecordingWithNoSessionRow_DoesNotStart`, `MobileShellRecordTests.REC_that_cannot_open_a_session_keeps_the_stream_and_says_so` |
| INV-REC-2 | Partly | `DeviceRefusalCrashTests.StartingLogging_WhenEveryDeviceRefuses_PutsTheToggleBackAndSaysSo`, `DeviceRefusalCrashTests.StartingLogging_WhenEveryDeviceRefuses_LeavesNoRecording` (new), `MobileShellStartOffUiThreadTests.A_start_the_busy_device_refuses_is_reported_and_the_button_comes_back`. A start that the firmware itself refuses is seen only as a silent board: finding 3. |
| INV-REC-3 | Yes | `LoggingModeOnConnectTests.REC_during_a_preview_starts_a_board_that_came_back_during_the_preview`, `LoggingManagerStreamRecorderTests.A_channel_that_was_turned_off_is_not_in_the_next_recording`, `ConnectionManagerFirmwareUpdateGuardTests.A_device_that_came_back_gets_its_selected_channels_back` |
| INV-REC-4 | Partly | Silent board: `StreamStallWarningTests.A_stream_silent_for_the_lost_time_is_declared_lost_with_a_reason_that_names_the_device`, `MobileShellSilentStreamWatchdogTests.A_stream_that_delivers_nothing_is_declared_dead_once_the_window_elapses`. Samples that cannot be stored: finding 5. |
| INV-REC-5 | Yes | `DeviceRefusalCrashTests.StartingLogging_WhenOneDeviceRefuses_KeepsTheSessionForTheRest`, `DroppedDeviceSessionStopTests.WhenOneOfSeveralDevicesDrops_TheSessionKeepsRunning`, `DroppedDeviceSessionStopTests.WhenTheLastDeviceDrops_TheSessionIsClosed`, `LoggingModeOnConnectTests.A_run_ends_when_only_a_board_that_connected_after_the_start_is_left`, `LoggingModeOnConnectTests.A_run_ends_when_only_a_board_that_refused_the_start_is_left` |
| INV-REC-6 | Partly | `WholeFrameSessionTests.A_stop_between_two_channels_of_a_frame_saves_whole_frames_only`, `SessionSampleWriterDurabilityTests.A_batch_whose_commit_fails_is_retried_and_lands_exactly_once`, `QuitDuringRunTests.Shutdown_waits_for_the_samples_of_the_recording_that_it_ends`. No test for a phone that suspends the app, or for a quit that waits longer than its limit. |
| INV-REC-7 | Partly | `StartOffUiThreadTests.A_stop_during_the_start_is_carried_out_after_the_device_has_started`, `MobileShellStartOffUiThreadTests.A_disconnect_during_the_start_stops_the_device_after_the_start`, `DeviceRefusalCrashTests.StoppingLogging_WhenTheDeviceRefuses_DoesNotEndTheApp`. No live stop is confirmed: finding 3. |
| INV-REC-8 | Partly | `LoggingManagerStreamRecorderTests.Stop_is_not_confirmed_until_the_paused_writer_commits_the_samples`, `MobileShellRecordTests.A_save_that_cannot_be_confirmed_is_never_reported_as_saved`, `DeviceLostNoticeShellTests.A_recording_is_reported_saved_only_with_its_committed_count`. The phone can say the opposite by mistake: finding 11. |
| INV-REC-9 | Yes | `MobileShellRecordTests.A_recording_that_a_lost_connection_ended_says_so_and_is_not_a_success`, `MobileShellRecordTests.The_next_shell_says_that_closing_the_app_stopped_the_recording`. After a crash: `RecordingMarkerTests.The_next_start_says_one_time_which_recording_the_crash_cut`, `MobileShellRecordTests.A_recording_that_a_crash_cut_shows_on_the_next_start`. |
| INV-REC-10 | Partly | Computer: `LoggingRunTests.AFullDisk_StopsARecordingBeforeItStarts_ButNoPreview`, `DiskSpaceMonitorCoordinatorTests.A_critical_reading_while_logging_stops_logging_before_showing_the_dialog`. Phone: finding 4. A full disk still refuses and stops a log on the card: [#1581](https://github.com/daqifi/daqifi-app/pull/1581) (merged since). |
| INV-REC-11 | Yes | `StartOffUiThreadTests.A_rec_from_idle_does_not_start_while_delete_all_runs`, `DeleteAllDuringImportTests.DeleteAll_WhileTheStoppedSessionIsBeingSaved_IsRefusedAndTheSessionsStay`, `SessionSaveConfirmationTests.A_second_window_cannot_delete_a_recording_that_this_one_still_makes` |
| INV-IMP-1 | Yes | `SdCardImportDeviceDisconnectTests.An_import_never_deletes_the_log_on_the_card` (new) |
| INV-IMP-2 | Partly | `SdCardImportChannelNamingTests.Without_a_record_the_devices_current_channels_neither_rename_nor_rescale`, `SdCardImportScalingTests.An_import_uses_the_scale_of_the_recording`, `SdCardImportScalingTests.With_no_known_scale_the_values_stay_volts_and_the_user_is_told`. The person does not read that a start time is only the time of the import: it is in the app log. CSV: [#1561](https://github.com/daqifi/daqifi-app/pull/1561) (merged since) and finding 12. |
| INV-IMP-3 | No | Left-out rows are told: `SdCardImportNaNTests.Csv_reports_a_cut_tail_and_preserves_every_complete_reading`. An import of nothing has the title "Import Complete": finding 6. |
| INV-IMP-4 | Partly | `SdCardImportAtomicityTests.An_import_that_throws_after_committing_samples_keeps_them_and_flags_the_session`, `SdCardImportAtomicityTests.A_reload_flags_a_session_left_mid_import_by_a_process_that_died`. In the list at once: [#1549](https://github.com/daqifi/daqifi-app/pull/1549) (merged since). Left-out rows: finding 7. |
| INV-IMP-5 | Partly | `SdCardImportAtomicityTests.A_cancelled_import_leaves_no_session_behind_even_after_a_committed_batch`. A part that cannot be removed: finding 10. |
| INV-IMP-6 | Yes | `SdCardImportAtomicityTests.Importing_the_same_file_twice_keeps_both_sessions`, `SdCardImportAtomicityTests.An_import_that_fails_leaves_an_earlier_session_of_the_same_name_alone` |
| INV-IMP-7 | Partly | `SessionStoreGateTests.APurge_CannotStartWhileAnImportHoldsAClaim_AndCanOnceItEnds`, `DeviceLogsImportBatchTests.Import_all_and_import_file_while_delete_all_holds_the_store_ask_for_nothing_and_say_why`, `MobileDeleteAfterRefreshTests.Delete_OfTheSessionThatAnImportWrites_IsRefusedAndTheImportGoesOn`. Quit: finding 8. |
| INV-IMP-8 | Partly | `DeviceLogsImportBatchTests.A_card_wide_failure_stops_the_batch_instead_of_re_failing_every_file`, `DeviceLogsImportBatchTests.A_failure_that_may_be_this_one_file_skips_it_and_the_batch_carries_on`. A full disk of the app: finding 9. |
| INV-IMP-9 | No | `DeviceLogsDeleteTests.It_asks_first_and_says_which_log_its_size_and_that_it_is_final` shows that it asks. It does not say if the log is in the app. [#1599](https://github.com/daqifi/daqifi-app/pull/1599) (merged since) marks imported logs in the list. |

## Findings

Each finding is a difference between a proposed rule and the code. The model work found them, and none is corrected here. No open issue and no open
pull request had them when they were written on 2026-12-24. They come from the source, so confirm each one before a fix. The worst are first.

1. **The app can end its own recording.** A board is connected by USB and records. The person types its WiFi address. The app does not know
   the serial number yet, so it connects, and the connect stops the stream. Only then does it see that this is the same board and says
   "already connected" (`ConnectionManager.RunConnectAttempt`).
2. **A change to another connection can leave no connection.** The computer closes the old connection before it opens the new one. If the new one
   fails, the person has neither (`RunConnectAttempt`, `SwitchToNew`). The phone opens the new one first.
3. **The app does not know if the board started or stopped.** It uses the calls of Core that send the command and do not ask the board
   (`AbstractStreamingDevice`). Core has `StartStreamingAsync` and `StopStreamingAsync`, which ask. If a stop cannot be sent, the computer says so. The
   phone writes that to the app log only and shows "Streaming stopped." (`MobileShellViewModel.StopStream`).
4. **The phone does not look at the free disk space.** The monitor is used only by the desktop view model.
5. **Samples that cannot be stored are not reported while the recording runs.** The writer keeps them in memory and tries again, and the app
   log has one line (`SessionSampleWriter`). The person learns it after the stop, perhaps hours later.
6. **"Import Complete" can mean that nothing was imported:** an empty log, no usable reading, an import that the database could not finish,
   and an IMPORT ALL that skipped each file (`SdCardImportReport`). The text below the title is right. `SdCardImportReportTests` holds the title in place.
7. **A session with left-out rows looks complete later.** The person reads it one time, after the import. The session has no mark.
8. **A quit does not ask while an import runs** (`DaqifiViewModel.QuitNeedsConfirmation`). It asks for a recording and for a firmware update.
9. **IMPORT ALL goes on when the app cannot store anything.** Only a fault of the board or the card stops it. With a full disk, it
   tries each remaining log too (`SdCardFailureClassifier.ClassifyLocalStorageFault`).
10. **A cancelled import that cannot be removed says nothing.** `ImportedSessionStore.Remove` returns false for this case, and `EndUnfinished` does not look at it.
11. **The phone can say "not written yet" about a saved recording** ([#1620](https://github.com/daqifi/daqifi-app/pull/1620), merged since, corrects it). It asks the writer a second time after the wait, and a new recording
    can have samples there already (`MobileStreamRecorder.ConfirmCommitted`).
12. **A CSV import that the system ends in the middle can show raw counts as volts.** The mark for raw counts is stored only at the end
    (`SdCardSessionImporter.CsvExport`). The import from the card stores it with each batch.
