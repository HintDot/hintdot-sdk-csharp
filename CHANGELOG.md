# Changelog

## 0.1.0-rc.9

- **How often an error came:** an error, a warning or a log line is still sent once per session, and what comes again is
  counted. While it goes on, once a minute, when the player steps away and before `session_end`, an `error_repeat` event
  carries the first one's `error_event_id` and the session's total in `repeats`. Repeats of a sent error count also past
  the 50 distinct ones. `ErrorFilter.Admit` and `AdmitLogged` have new overloads that take the time and return a
  `ReportedError`, null for one that is not sent. The previous signatures work as before.

## 0.1.0-rc.8

- **Why the system closed the game:** with `HintDotHost.ProcessId` and `RecentExits`, Android's records of ended runs,
  `session_end` of a session left open says more in `cause`: `crash`, `hang` with `anr: true` when Android closed the game as
  not responding, and the new `memory` and `user`. `foreground` says whether the player saw the game. `ExitCause` holds the rule.
- **Freezes the game came back from:** the first tick after 2 seconds or more without one queues a `freeze` event with
  `duration_ms`, and `loading` when `SetLoading` was on during it. At most 20 a session. A sleeping machine, an
  unfocused game and the load before the first tick are not freezes. Only with `HintDotHost.WatchHangs`.
  `HangWatch.Beat` returns the freeze it ended, and `HangWatch.Reset` starts the count again.
- **The memory the game takes:** `HintDotClient.Memory` takes a reading a second, and `session_end` carries the highest
  one, the median and the number of seconds (`mem_peak_mb`, `mem_median_mb`, `mem_seconds`), and the highest committed
  memory where the system tells it (`mem_committed_peak_mb`). A jump of 64 MB is saved at once, so a session that ran out
  of memory still sends it on the next launch. `HintDotConfig.CollectMemory = false` turns it off.
- **How the game starts:** `HintDotClient.FirstFrame` and `GameReady` time the start from the start of the process
  (`ProcessAge`). `session_end` of the first session of a launch carries `start_ms`, `start_ready_ms`, how far the start
  got (`start_stage`) and whether it was the first launch of the build (`start_first`). In full mode a launch in which
  the player gives the consent sends none. `HintDotConfig.CollectStartup = false` turns it off.
- **An idea category for feedback:** `FeedbackRules.Idea` (`"idea"`) beside `Bug` and `Other`, for a feature or a
  change the player asks for.
- **The app's data deleted on HintDot starts the install again:** every batch names the data epoch it was made for. A batch the server
  refuses as made for deleted data (HTTP 409, `DATA_EPOCH_CHANGED`) drops what was queued but the players' feedback messages, which go again with their screenshots (one written offline after the deletion is kept), ends the open session
  without a `session_end` and starts a new one at the next tick, event or return to the front, with `session_start`,
  `session_num` 1 and `first_launch`, under the same install id. Stability, Retention and the first-session funnel see
  the player again without a restart of the game.
- **A screenshot with a feedback message:** `HintDotClient.KeepScreenshot` keeps the JPEG the engine layer took, and
  `SendFeedback(..., attachScreenshot: true)` sends it. The picture goes in its own request once the server stored the
  message, and is dropped with a message that was refused. With consent it waits on disk while offline and goes at the
  next launch. Without consent it stays in memory only. A "no" or an opt-out drops every picture
  that waits, in memory too. A picture that is not a JPEG is not
  sent, with a warning, and the message still goes.
- **Feedback files wait by size, not by number:** any number of pictures and saves waits, up to
  `HintDotConfig.MaxFeedbackFilesMb` on disk, 200 by default, and 25 MB in memory without consent. Past it the oldest
  file goes with a warning, never the newest message's, and its message is still sent. How large one file may be is the
  server's to say: `ScreenshotRules.MaxBytes` and `MaxSide` are gone, and a refusal's warning carries the server's reason.
- **The verbose log names the server that gave no answer,** so a forgotten port shows, and says that a message without
  consent is still waiting to be sent.
- **A save that takes the game long:** `HintDotClient.SetFeedbackSaveProviderAsync` takes a provider that returns a task. The
  message goes at once and the save follows it. A token tells the game when nobody needs the save any more.
- **`HintDotClient.DiscardFeedback`:** the player closed the form. The kept picture and save are dropped, from disk too.
- **A save file with a feedback message:** `HintDotClient.SetFeedbackSaveProvider` registers the game's provider,
  which returns `HintDotSave.FromBytes` or `HintDotSave.FromFile`. `CaptureFeedbackSave` calls it when the player opens
  the form, copies and gzip-compresses the save on a worker thread and reports its size, and
  `SendFeedback(..., attachSave: true)` sends it after the message, with its name and when it was written. The message
  never waits for it. A file the game writes while the SDK reads it is not sent either, with a warning. With consent
  it waits on disk, without consent in memory only. `HintDotConfig.SaveFilesOnWifiOnly`, on by default,
  holds it while
  `HintDotHost.IsUnmetered` says the connection is metered. A save that fails or takes long to upload never holds a
  screenshot: each retries on its own.
- **A screenshot or save the service does not store** (HTTP 409: the app takes none, or the player reached the day's
  limit set in the app's settings) is dropped with a warning that says so.
- **`ITransport.PostFile`:** a new member for the files of feedback messages, from bytes or streamed from a file. A
  transport of your own implements it.
- **`ScreenshotMarkup`:** the player's marks on a screenshot before it is sent, on raw RGBA pixels: pen strokes, opaque
  boxes that hide a part, Undo and Clear, and the mapping of a point on screen to the picture's pixels.

## 0.1.0-rc.7

- **`app_update` says what changed:** a new property `changed` with the value `version` (a new version number) or `rebuild` (a new build of the same version).

## 0.1.0-rc.6

- **A quit sends what is queued:** with `HintDotHost.QuitTransport` set, `HintDotClient.Quit` sends the batch with
  `session_end` first, then the player's messages held in memory, then the rest of the queue oldest first, and waits for
  the answers up to `HintDotConfig.QuitSendWait` in all, 2 seconds by default. The wait ends at the last answer. What got
  no answer in time stays on disk for the next launch, and the server drops what it already stored. Offline, during a
  backoff or after a 401 the quit does not wait. Without consent or after an opt-out it sends only the player's
  messages.
- **A "no" never lets its events go when the queue's file is held open:** a batch being filled that a "no" or an opt-out
  can neither delete nor empty is kept out of sending under a `current.cleared` marker, also after a restart and a later
  "yes". New events wait in memory until the file can be emptied.
- **A batch never holds more events than the server accepts** when events waited in memory because the queue's file
  could not be written: they are written as several batches. One batch of them all was refused and dropped.
- **`HttpClientTransport`:** a transport on `HttpClient` that answers off the calling thread, for the quit.
- **The verbose log times a quit's send:** `Sent 1 event(s) on quit: HTTP 202 in 194 ms.` A quit that does not wait
  says so, not "no answer within 0 ms".

## 0.1.0-rc.5

- **Events go to `/v1/events`:** `HintDotClient.IngestPath` was `/api/v1/events`. The endpoint stays
  `https://api.hintdot.com`, and the service still accepts the old path from earlier versions.
- **Player feedback:** `HintDotClient.SendFeedback(text, category, props, attachDetails)` sends a message the player
  wrote in the game's own form, at once. With consent, or in anonymous mode, it belongs to the session, so the
  Feedback screen shows what the player did before it. Without consent it is still sent, as the message alone, held in
  memory and never written to disk. The category is `bug` or `other`. With `attachDetails` the message carries the
  game's last log lines (`AddLogLine`), every absolute path cut to its file name. At most 5 messages a minute.
- **Paths in a crash's log:** every absolute path is cut to its file name wherever the disk is mounted
  (`/media/<user>/…`, `/run/media/<user>/…`), not only under the usual home folders. A URL keeps its address, without
  the query and fragment, where before it was cut to its last part.
- **Nothing before the player answers:** full mode no longer keeps events in memory until the consent answer. They
  are dropped, and a "yes" starts the install's first session at that moment, with `session_start` and
  `first_launch`. `HintDotStatus.Held` and `HintDotClient.MaxHeld` are gone.
- **No `debug` field in a batch:** the server keeps builds apart by key, one app per build kind, and never read
  it. Development builds still send every 2 seconds.
- **Level counts follow a data deletion:** the server names the app's data epoch in each answer, and the SDK keeps
  it in `state.json`. After "Delete all data" in HintDot the epoch changes and the level counts start again, so the
  first attempts after it are not replays. Level events carry the epoch they were counted for (`data_epoch`), and
  the server drops the counts of those counted before the deletion.
- **Focus before the answer counts:** a game unfocused or paused before the consent answer starts its first session
  inactive at the yes, not as played.

## 0.1.0-rc.4

Changes since rc.3:

- **Level counts:** `level_start`, `level_complete` and `level_fail` carry `attempt`, the start's number among the
  install's starts of the level, and `passes`, the install's completes of the level before it. The counts are kept
  in `state.json` across launches, also in anonymous mode, and go with a "no" or an opt-out. Up to 1000 levels
  are counted (`HintDotClient.MaxCountedLevels`). Only a `level_complete` right after a `level_start` of its level
  in the same session counts as a pass. A `level_complete` or `level_fail` without one is sent with a warning.
- **Frame rate:** `HintDotClient.Frame()`, called once per rendered frame, counts the frames of each second
  of play. `session_end` carries the session's median FPS, its 5th percentile, the seconds measured and the
  slow ones (fewer than 27 frames). A second some part of which the game was unfocused, paused or loading is
  left out. A crashed or killed session sends what it counted by its last save. `HintDotConfig.CollectFps`
  turns it off.
- **`HintDotClient.SetLoading(bool)`** marks a load the game blocks on, so its seconds are left out.
- **`HintDotClient.SetQuality(string)`:** the game's quality level, sent on `session_end`.
- **Log lines:** `HintDotClient.ReportLog(HintDotLogType, message, stack)` sends a line of the game's log: an
  error or a failed assertion as an `error` event (type `LogError` or `LogAssert`), a warning as a `warning` event,
  any other line as a `log` event. `HintDotConfig.ReportLevel` picks what is sent: `None`, `Exceptions`, `Errors`,
  `Warnings` (the default) or `Logs`. Each distinct line is sent once per session, told apart by its message. Warnings
  and other lines have a cap of 50 each, so they never crowd out the errors.
- **Breaking: `HintDotConfig.ReportErrors` is gone.** `ReportLevel = HintDotReportLevel.None` sends no error,
  `Exceptions` only unhandled exceptions, as `ReportErrors` did.
- **Fix: engaged time was about 3% short at 60 FPS**, more at higher frame rates. Each `Tick` dropped the
  fraction of a millisecond since the last one. It is now carried to the next.

## 0.1.0-rc.3

Changes since rc.2:

- **Level events go at once:** `level_start`, `level_complete` and `level_fail` are sent with the next
  `Tick`, not at the 30-second interval, so a player who quits right after a level still sends it. The
  names are `HintDotClient.LevelStartEvent`, `LevelCompleteEvent` and `LevelFailEvent`.
- **`Flush` is never lost:** a flush asked while a request is in flight, during a backoff or offline is
  kept and sends as soon as sending is allowed again.

## 0.1.0-rc.2

Changes since rc.1:

- **Verbose log:** `HintDotConfig.VerboseLog` sends every event queued, held or dropped and every send's
  outcome to `ILog.Info`. Off by default.
- **`HintDotClient.Status()`:** the events queued and held, the last answer, the next try during a
  backoff and a stop after 401.
- **`ILog` has a new method `Info`.** A custom `ILog` written for rc.1 must implement it.

## 0.1.0-rc.1

First release candidate.

- **Disk queue** with batches and backoff. A full queue (10 MB) drops ordinary events first and keeps
  `session_start`, `session_end` and `crash`. A batch that cannot be read stays whole, and a file that
  cannot be deleted (held open by another process, as on Windows) is never sent twice.
- **Sessions** with recovery of a lost end, and `heartbeat`.
- **Consent modes.** Full mode sends nothing until the player answers: before the answer the events
  are held in memory only. `SetConsent(true)` sends them under the new install id in the same session,
  so a player who agrees is one player, not two. `SetConsent(false)` drops them and stops collecting,
  on later launches too. At most 1000 events are held, plus every session start and end. Anonymous
  mode uses an id renewed each UTC week and is the developer's choice for the whole game, not a
  fallback after a refusal. An opt-out stops collecting.
- **Errors** with stack frames parsed on the device, and native crash and freeze reports for Windows
  games.
- **Warnings** for events the device or the server refused, so a typo shows in the console.
- Analytics never breaks the game: public calls do not throw for bad input, I/O or network.
