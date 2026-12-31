# Meetus Privatus

A private meeting transcriber for Windows 11. Press Start, watch the text appear as the meeting goes, and get a summary with action items when you stop. Prior meetings stay in the app.

It captures the mic and everything played through the selected output device, using the local speech model you choose and a local AI model for summaries. It works independently of Zoom/Teams processes, so there is no app to select. No accounts, server, or cloud, and your meetings never leave your PC.

**Prototype:** public-audio recognition, output-device pipeline, and synthetic summary tests pass. Real Zoom/Teams calls, accent accuracy, summary quality on real meetings, and smooth operation on a low-powered laptop still need validation. Automatic meeting detection and individual-speaker diarization are deferred.

## Install

1. Use Windows 11 x64 and install the [Microsoft Visual C++ x64 redistributable](https://aka.ms/vc14/vc_redist.x64.exe).
2. Download `MeetusPrivatus-win-x64-Portable.zip` from [Releases](https://github.com/oana-ffg/meetusprivatus/releases) and use **Extract All** into a local folder you can write to, outside network drives, links/junctions, and cloud-placeholder folders. No installer or administrator rights are needed.
3. Allow desktop apps to access the microphone in Windows **Settings → Privacy & security → Microphone**. Use headphones, select the intended Windows default output and default communications microphone, and use those same devices in Zoom/Teams.
4. Open `Meetus Privatus.exe`, press **Choose model…**, select **Telegram TinyASR** or another transcription model, and press **Save**. Press **Start recording**, and **Stop recording** when the meeting ends. Otherwise capture stops after 60 minutes.
5. For summaries, press **Download the summary model** the first time the app offers it (about 2.7 GB, one time). Transcripts work without it.

The ZIP includes the .NET runtime and verified TinyASR, Whisper and Silero models. No account, SDK, or GPU is required. Releases are not code-signed, so Windows or a managed machine's policy may warn about or block them. To remove the app, delete its folder and `%LOCALAPPDATA%\MeetusPrivatus`; check first that you have kept any meetings you want from its `transcripts` folder.

## Use it

**On first launch, press Choose model…, select a transcription model, and press Save. Then press Start recording and Stop recording.** This one-time choice also appears after updating from an earlier preview. Telegram TinyASR and Whisper base.en are included for offline use. Nothing is selected automatically.

- **While recording:** text appears on the Transcript tab, merged from both sources in time order and labelled **Mic** or **Playback**. Expect it 20 to 40 seconds behind the conversation. Scrolling up to reread stops it following; **Jump to latest** resumes.
- **After you stop:** the rest of the audio is transcribed, then the summary appears: overview, action items with owners and deadlines, decisions, and key points. Each action item's timestamp links to that moment in the transcript, so you can check it. Copy the summary or transcript with one click.
- **Prior meetings:** they are listed on the left. Summaries give them readable titles. To delete one, right-click it and confirm. Deletion is permanent: it skips the Recycle Bin.
- **Settings** (gear icon): microphone, output device, auto-stop duration, save location, transcription model, summaries, GPU use, and screen-share privacy. Changes apply to the next recording.
- **Report Issue** at the bottom of the sidebar opens a form where you can describe the problem and optionally leave a reply email. Every report sends the app version and OS version. Diagnostic sharing starts off. If you enable it, review the exact text before sending. If sending fails, you can copy the report and choose [**Open Public GitHub Issues**](https://github.com/oana-ffg/meetusprivatus/issues). The copied report leaves out the reply email and diagnostics. You can copy reviewed diagnostics separately. GitHub issues are public — don't post meeting details or email addresses.

**The window is hidden from screen sharing and screenshots by default.** Live text can include notes you spoke while muted, so sharing your whole screen shows nothing where this window is. You can turn this off in Settings.

Closing the window while recording asks whether to stop, so the mic never keeps running with nothing on screen. What was captured still finishes transcribing in the background, and its summary is written the next time you open the app. If the app itself crashes, the recording continues; reopen the app to get back to it.

**Playback capture includes every app on the selected output device**, including notification sounds, music, and browser audio. Speech from those sources can appear in the transcript and summary. Closing Zoom/Teams does not stop capture.

The default mic is the Windows **communications input**; playback uses the Windows **default output** at session start. If the meeting uses different devices, choose them in Settings. Headphones are the baseline. The app keeps the chosen devices throughout a session; it does not follow default-device changes or record other outputs.

**Mic capture continues while muted in Zoom/Teams**, including spoken notes to self, and those notes can appear in the summary. App mute only controls what meeting participants hear.

### Transcription models

**To use Telegram TinyASR, open Settings → Transcription, choose Telegram TinyASR and press Save.** The app keeps your choice across updates. It uses the English setting of Telegram’s en-ru-uk pack on your CPU. No Telegram account, connection or separate download is needed. TinyASR can miss or mishear a short phrase near a clip boundary, especially after silence. A missed phrase may leave no gap marker.

Whisper base.en is also included. You can download and delete additional models in Settings. Downloading runs in a separate helper process and only when you press the button. Selecting one applies to future recordings, and each meeting's heading shows which model transcribed it. Downloads pause while you record.

| Model | Download | Word errors, 20-second clips | Word errors, Indian English speaker | Speed | Peak memory |
| --- | --- | --- | --- | --- | --- |
| Telegram TinyASR (English) | Included | Unmeasured | Unmeasured | Unmeasured | Unmeasured |
| Whisper tiny.en | 32 MB | 8.7% | 14.8% | 5.6× realtime | about 230 MB |
| Whisper base.en | Included | 7.6% | 13.8% | 2.6× realtime | about 300 MB |
| Whisper small.en | 190 MB | 4.4% | 7.8% | 0.8× realtime | about 540 MB |
| Parakeet TDT 0.6 v3 | 671 MB | 3.8% | 5.9% | 6.1× realtime | about 1 GB |

These came from one thread on a mid-range development desktop, using public recordings of people reading aloud, so treat them as a comparison and not a promise. A low-powered laptop will be slower, and real meetings are harder. **A model has to run faster than the speech it transcribes, with both mic and playback sharing it.** Whisper small.en did not keep up even on that desktop, so text falls further behind during long stretches of speech, and capture stops if pending audio reaches its one-hour limit.

Parakeet v3 is multilingual and detects the language itself, with no way to fix it to English, so a clip can occasionally come out in another language. To import a model offline, place its files in `models` beside `Meetus Privatus.exe`, with Parakeet's in a `parakeet-tdt-0.6b-v3-int8` folder.

### Summaries

Summaries run after the recording, never during one, so they cannot slow down a meeting. Starting a new recording pauses any unfinished summary, which restarts afterwards. The default model uses about 3.2 GB of memory while it runs, released when it finishes.

**CPU or GPU:** summaries use the CPU by default. **Use the GPU for summaries** in Settings runs them through Vulkan, which covers integrated and discrete GPUs without vendor-specific installs. If that fails or no usable GPU exists, the summary runs on the CPU instead, and its footer says which was used. Transcription always stays on the CPU, so a GPU shared with your webcam and screen sharing stays free during a meeting.

As a guide, a 40-minute transcript took about 16 minutes on a mid-range desktop CPU and under a minute on a mid-range discrete GPU. A low-powered laptop will take longer, and an integrated GPU sits somewhere between, so it is worth trying both.

To use a different local model, choose any GGUF chat model file in Settings. llama.cpp must recognize the model's chat format, and the app says so if it does not.

Summaries are machine-generated from a machine transcript and can get things wrong, so check anything important against the transcript. Owners, deadlines, and timestamps are checked against the transcript and dropped if they do not appear there; that catches invented details, not every misunderstanding.

## Update

**Press Check for updates at the bottom of the sidebar, then Restart to update when it is ready.** Saved meetings, settings, and downloaded models are kept. Updating is refused while a recording is running or finishing.

The app never checks by itself. Pressing the button runs a separate helper process that contacts this repository's public GitHub Releases and downloads the verified package. The app and recording process stay offline, and the update helper reads no meeting content. Package hashes detect corrupted downloads, but releases are not publisher-signed, so authenticity relies on HTTPS and control of the GitHub repository.

**Without internet:** extract the new ZIP into a new folder, then move the `transcripts` and `models` folders across from the old one. Settings live in `%LOCALAPPDATA%\MeetusPrivatus` and carry over. For the summary model, place a verified `Qwen3.5-4B-Q4_K_M.gguf` in `models` beside `Meetus Privatus.exe`, or choose a local GGUF file in Settings.

Versions before 0.2 used a different updater and cannot update to this one. Install the new ZIP once as above, moving your old `transcripts` folder in if you want those meetings listed.

## Files and limits

Meetings are saved in the `transcripts` folder beside `Meetus Privatus.exe`. Each session contains timestamped UTF-8 `local.txt` and `remote.txt`, canonical transcript records under `segments`, lifecycle metadata in `session.json`, and `summary.json`/`summary.md` once summarized. Remote participants are grouped together; `remote.txt` is honestly labelled as all playback on the selected output, which may include other apps. No invented identities. Text stays until you delete the meeting in the app, or delete its session folder yourself; `segments` and the summary files contain private spoken content too. Deleting in the app removes only the files it wrote, so anything you added to the folder stays, and the app says so.

Settings and status live in `%LOCALAPPDATA%\MeetusPrivatus`. Set another destination in Settings; it affects future sessions, and the app lists meetings from the current destination only. Choose local storage if you do not want another program synchronizing the text.

State, output, and model paths must use local drives without links/junctions or cloud placeholders. UNC and mapped network drives are rejected before opening them. Ordinary local backup/synchronization software is still outside the application's control.

Defaults: one CPU inference thread for transcription, BelowNormal priority, and a 20-second clip maximum. `Threads` (1 or 2) and `ClipSeconds` (5 to 30) in `config.json` adjust these; more threads may increase contention, and shorter clips can increase recognition overhead. No automatic escalation occurs. A baseline CPU runtime is included for processors without the optimized runtime's instruction support.

Recording auto-stops after 60 minutes by default. This is separate from the shared pending-audio limit: both streams share an hour of pending session time and about 220 MiB of PCM. Processed clips are deleted promptly. At age/storage limits capture stops, completed text survives, and gaps are marked. Only expiring clips are discarded; newer pending speech can still finish within its own deadline. Finishing after Stop or auto-stop remains bounded by the same retention policy.

Speech models can mishear accents, names, numbers, silence, and words split at clip boundaries. Timestamps are approximate: when an endpoint supplies no usable native clock, capture uses a common monotonic arrival estimate and sample progression. This is a memory aid. Development-machine performance does not establish performance during screen sharing on a low-powered laptop.

## Interruption and privacy

After a crash, the app retries cleanup when it opens and before recording. If another program keeps a clip locked, temporary audio can remain on disk. Close anything using the files and reopen the app to retry. You can still read saved meetings, but recording waits until cleanup succeeds. Cleanup skips active recordings and preserves unrelated files and finalized text.

Recording and summarization run locally. The app has no telemetry, automatic downloads, or network listener. Summaries run in-process with llama.cpp, with no local server. Downloading a model, checking for updates, and sending an issue report each require a button press and run in a separate helper process. The report helper sends the text you enter, app version, and OS. It attaches the diagnostic preview only if you opt in. The preview includes selected metadata such as transcription model names from the app’s catalog, timing, and error counts. Audio, transcripts, meeting summaries, participant names, device identifiers, and file paths are excluded. The app talks to the recording process over a current-user-only named pipe. Newly created private directories restrict access to the current Windows user. OS memory/paging/dumps/backups, a compromised OS, and user-configured synchronization remain outside the app's control. Ordinary deletion is not forensic erasure. Zoom/Teams use their own network connections.

Failures are shown in the app; there are no notification pop-ups. Audio-device failures stop or fail a session instead of silently rerouting capture.

## Development

Prerequisites: Windows 11 x64, the [.NET 10 SDK](https://dotnet.microsoft.com/download/dotnet/10.0), and the [Microsoft Visual C++ x64 redistributable](https://learn.microsoft.com/en-us/cpp/windows/latest-supported-vc-redist). Building TinyASR also requires Git 2.49 or newer, Rust 1.89 or newer for x86_64-pc-windows-msvc (with rust-docs for publication) and the Visual Studio C++ build tools with a Windows SDK. The first build fetches pinned source into `.artifacts` and compiles the DLL locally. From the repository in PowerShell:

```powershell
.\scripts\download-models.ps1            # speech models, into .\models
.\scripts\build.ps1                      # warnings-as-errors build and behavioral tests
.\scripts\build.ps1 -Publish             # also publishes to .artifacts\publish
.\scripts\test-native.ps1                # real speech, playback capture, CPU baseline, summary model
.\scripts\test-updates.ps1               # a real portable update from one version to the next
```

Copy `models` into `.artifacts\publish\models` to run the published app. `MeetusPrivatus.exe --state-dir PATH` isolates development state.

`download-models.ps1` fetches revision-pinned Telegram TinyASR with its Silero detector (~35 MB total) and Whisper base.en Q5_1 (~60 MB) with its Silero detector (<1 MB). The script checks sizes and SHA-256 hashes, reuses valid files and refuses to overwrite a corrupt one. `-Model base.en` fetches unquantized English base for accuracy comparison. The app's buttons fetch the summary model and the other transcription models.

The normal suite skips native checks and uses a scripted model for summaries, so it needs neither audio devices nor the summary model. Its window tests render the real windows off-screen. Set `MEETUS_UI_SNAPSHOTS` to a folder to save what each state looks like.

`test-native.ps1` downloads a hash-pinned **public JFK speech fixture** if absent, tests TinyASR and Whisper speech/silence and output-device playback-to-text, validates baseline CPU in a fresh process, and, if they are in `models`, runs Parakeet and runs the summary model on the CPU and GPU. The playback check briefly plays quiet public speech through the current output device and never opens the mic. Close meetings/media first: it refuses unrelated active playback before/during capture and before writing/transcribing captured data. This polling guard cannot guarantee detection of very brief sounds.

The issue-reporting protocol tests also run on macOS and Linux with the .NET 10 SDK using `dotnet test tests/Meetu.IssueReporting.Tests/Meetu.IssueReporting.Tests.csproj`.

`test-updates.ps1` packages two versions, extracts the first, presses the real buttons through UI Automation against a local feed, and checks that the new version runs and that synthetic meetings and the model survive. It opens no mic and does not contact GitHub.

Keep generated models/audio/transcripts/test outputs/publication ignored. See [REQUIREMENTS.md](REQUIREMENTS.md), [SPEC.md](SPEC.md), and [AGENTS.md](AGENTS.md) for scope and outstanding acceptance checks.

## Releasing

Set `Version` in `Directory.Build.props`, write notes under `releases/`, and get the commit onto `main`. Then run `.\scripts\release.ps1 -ReleaseNotes releases\<version>.md`. It requires a clean checkout matching GitHub's `main`, runs the build and tests, packages into a fresh folder, uploads a draft with all assets, and publishes it. `.\scripts\package.ps1` builds the same files locally without uploading anything. A version must never be reused for different binaries. Preview versions are marked as pre-releases, and the updater includes them.

## License

[MIT](LICENSE), attributed to Meetus Privatus contributors. Dependencies/models retain their own terms; see [THIRD-PARTY-NOTICES.md](THIRD-PARTY-NOTICES.md) and `licenses/`.
