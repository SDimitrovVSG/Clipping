# Local Shorts Studio — Phase 7

Local-only .NET 10 ASP.NET Core app with HTML, CSS, and vanilla JavaScript.
No database, accounts, payments, API keys, or cloud AI. The application never installs
tools or downloads models automatically.

## Current scope

- Local video upload (MP4/MOV/MKV/WebM/AVI), extension, signature, size, and permission validation.
- Strict HTTPS YouTube URLs; yt-dlp metadata extraction and bounded direct media downloading.
- FFprobe validation of video/audio tracks and duration; FFmpeg 16 kHz mono PCM extraction.
- `ITranscriptionService` / `WhisperCppTranscriptionService` for local multilingual transcription.
- Word-oriented full JSON timestamps, overlapping audio chunks, shared-phrase stitching, and explicit boundary warnings.
- Transcript inspection and JSON downloading through the browser.
- Local Ollama clip suggestions with strict structured-output, source-quote, and duration validation.
- Sentence-aligned ranges with exact transcript timestamps and deterministic non-overlap selection.
- Configurable clip count/durations, candidate cards/JSON, and saved-transcript restoration without retranscription.
- Explicit FFmpeg rendering of selected ranges as 1080x1920 square-pixel H.264/AAC MP4s.
- Center/manual crop or full-picture fit with black bars, validated output, browser playback, individual MP4 download and saved-suggestion restore.
- Optional timestamp-grounded ASS captions: short word groups, moving active-word highlight, bold outlined text and typography controls.
- Results-first previews, current-generation MP4 ZIP downloads and saved-video restoration without AI or re-encoding.
- Private, uniquely named per-job directories; a bounded background queue and in-memory status tracking.
- Polling UI, progress, error reporting, cancellation, and retained-input cleanup.
- Startup checks for FFmpeg/ffprobe, yt-dlp/Deno, whisper.cpp, model files, and local Ollama.
- Model selection from configured Whisper models and editable local Ollama model name.
- Permanent NUnit unit/integration tests, bounded saved restoration and job-scoped export cancellation.

Analysis stops at `ReadyForVideoGeneration` (70%) for crop review. Explicit rendering
stops at `ReadyForCaptions` (90%) when captions are disabled, or `ReadyForExport` (95%)
when captions are enabled, not `Completed`. ZIP downloads are available at either stage;
on-demand exporting does not change the job's rendering/caption progress.
These are ready-to-download states, not stalled jobs; no further background stage is pending.
Failed analysis returns to `ReadyForClipSelection` (55%) with an explicit error and retained
transcript. Ollama is not required for transcription. The system API reports
`transcriptionReady`, `youTubeReady`, `clipSelectionReady`, and `renderingReady` separately.

## Run

Install the .NET 10 SDK. From the solution directory:

```powershell
dotnet build .\Clipping\Clipping.csproj
dotnet run --project .\Clipping\Clipping.csproj
```

In Visual Studio, select the **Clipping** launch profile and press **F5** or **Ctrl+F5**;
the browser opens **http://localhost:5010** automatically. Command-line `dotnet run`
does not launch a browser; open that address manually.
**To test with your existing video:** press Ctrl+F5, open the browser, select
**Saved transcripts > Restore saved videos**, then play the saved MP4 and click
**Download all MP4s as ZIP**. Extract the ZIP in Downloads and play the video.
Keep the app running until downloading finishes. No Ollama, new transcription or
re-encoding is needed; ffprobe checks the saved output before accepting it.
Your stored crop/caption settings are restored. Missing or invalid renders produce
an error; restore suggestions instead and render a new batch. Expand the collapsed
**Review suggestions and change crop/caption settings** section to change crop/captions.

**To rerender with captions:** select
**Saved transcripts > Restore saved suggestions**, leave **Center crop** selected,
check **Enable word-highlighted captions**, then click **Render MP4s with these settings**.
At 95%, play the video and click **Download MP4**. Check that the active word changes
color with speech and that text stays inside the safe area. Defaults are Arial, 64 pixels,
white text, yellow highlight and bottom position. To keep Phase 4 output, leave captions
unchecked (90%). Font, size, text/highlight colors and top/center/bottom placement are editable.
Ollama is **not required** for this flow. Your saved `candidates.json` is validated and
reused with its own selection settings; the downloaded copy in Downloads is not needed.

For new transcription/clip analysis, start the portable Ollama server in a separate
PowerShell window first:

```powershell
$env:OLLAMA_HOST = '127.0.0.1:11434'
$env:OLLAMA_MODELS = Join-Path $PWD 'Clipping\models\ollama'
$env:OLLAMA_NO_CLOUD = '1'
$env:OLLAMA_NUM_PARALLEL = '1'
$env:OLLAMA_MAX_LOADED_MODELS = '1'
.\Clipping\tools\ollama\ollama.exe serve
```

The installed default `qwen3:4b` model is in that project model folder; use the same
`OLLAMA_MODELS` when explicitly pulling another model. Do not start a second
server if port 11434 is already in use. Stop the server with Ctrl+C when finished.
After an app restart, use **Saved transcripts > Restore transcript**, then
**Analyze transcript with settings above**. No new download or transcription is needed.
Alternatively restore saved suggestions and skip AI analysis altogether. Rendering is
explicit so you can review the selected clip and choose a crop before encoding.
To preserve the full source picture, choose **Video framing > Fit full video - black bars**
and render again. The output remains vertical 1080x1920 (9:16), with landscape footage
centered between black bars above/below instead of cropping its sides. Taller-than-9:16
footage gets side bars. Center/manual crop remain available; captions still use the
full vertical canvas. Saved render settings retain the selected framing mode.
AI analysis windows budget the complete prompt (transcript, compact eligible ranges,
schema and instruction/retry headroom), not just transcript text. Long transcripts
are split with the same required temporal overlap; no segments are silently dropped.
The model token-budget check still rejects potentially truncated analysis.
Model prompts carry each segment's original index and speech, without repeating
word-level timestamps that the model does not need to choose a range. Eligible ranges
still include their duration and inclusive segment indices; C# retains every exact
source timestamp for validation, quotes and rendering. This lets dense two-minute
transcripts fit a complete prompt with a 120-second maximum instead of requiring
an impossible overlapping split. Truly undersized budgets still fail explicitly.
AI minimum/maximum durations are bounds and preferred duration is a preference,
not an exact cut. Use **Manual clips** for an exact range such as `0:00` to `2:00`.
The application binds to loopback and rejects non-local hosts/clients and cross-origin requests.
Do not expose it through a tunnel, reverse proxy, or public interface. Only upload videos
you own or are authorized to use; no cookies, authentication bypass, or DRM bypass is supported.

### Whisper timestamp errors

Whisper timestamp failures report the chunk/segment number, offending local interval,
audio duration and specific validation reason, without logging transcript speech.
Out-of-order speech is rejected rather than sorted, and in-audio speech is not
silently discarded or assigned invented timings. On a validation failure, only the
affected chunk is re-transcribed once in overlapping audio windows of at most 30
seconds, with fresh
text context (`--max-context 0`) and segment timestamp decoding disabled
(`--no-timestamps`). Word-token timestamps are still requested through
`--output-json-full --max-len 1 --split-on-word`. In whisper.cpp 1.7.6, a residual
decoding pass can otherwise spread the last real words over padded audio beyond
the physical window. Disabling segment timestamp decoding in short-window recovery
avoids that pass while retaining audio-derived word timing. These remain estimates,
not guaranteed frame-accurate forced alignment.

Both normal and recovery output pass the same strict finite, ordered, in-audio
timestamp checks, with only the original 100 ms end-rounding allowance. No 250 ms
special case or out-of-audio suffix dropping is used. Recovery uses the same overlap
stitching as normal transcription and records a synchronization-review warning in
the saved transcript. Review recovered chunk boundaries before publishing captions.
Progress resumes when that original chunk finishes;
the extra Whisper runs can take longer. Cancellation still stops recovery.
If any short-window retry also has invalid timing, the job fails explicitly without
further retries. Keep the original input and share the detailed error; failed
pre-transcript jobs and temporary Whisper JSON are cleaned up. Invalid JSON, missing
tools and other non-timestamp failures are not retried. For exact cuts without speech
analysis, use the manual workflow below.

## Manual clips (no transcription or AI)

Open **Manual clips (no AI)** in the page navigation, or visit
**http://localhost:5010/manual.html**. The original AI workflow remains on the
AI clips page; each page lists only its own job type.

1. Upload a local video or enter one authorized public/unlisted YouTube URL and
   confirm permission. Click **Prepare video**. Existing file-size/duration limits,
   source validation and YouTube network restrictions still apply. The source must
   have video and audio tracks. YouTube downloads still require yt-dlp and Deno.
2. After video inspection, choose **1-10 clips** and enter each start/end time.
   Supported forms are seconds (`45.5`), `M:SS` (`0:45`) and `H:MM:SS`
   (`1:02:30`), with optional decimal seconds. `2: 50` is also accepted.
   Each range must be **1-180 seconds**, with start before end and end no later
   than the source duration. Ranges can overlap and keep the order entered.
3. Choose **Fill 9:16** (center crop) or **Fit full video - black bars** for the
   entire batch, then click **Render these clips**. Fit preserves the complete
   picture in a 1080x1920 frame; landscape footage has black bars above/below.
4. Preview/download MP4s individually or download the current batch as ZIP.
   Expand the clip controls to adjust times or framing and render a new batch.

Only FFmpeg/ffprobe are needed for local manual clips. No audio extraction,
Whisper transcription, Ollama inference, invented transcript or AI score is used.
Original audio is included in the output (AAC); transcript captions are not offered.
Source preparation pauses at 70% for your input; MP4s are ready at 90%.

The private job folder stores `manual.json` (source duration and explicit ranges),
the source video, `renders.json` and generation-specific MP4s. **Saved manual
videos** can restore source/ranges or verified MP4s after an app restart, independently
of saved AI transcripts. A render failure retains source/ranges for retry. A newer
range plan that no longer matches an older render manifest cannot restore that batch
as current; restore the source and render again. Previous batches remain on disk
until normal job retention cleanup. Cancelling an unfinished manual preparation
deletes that incomplete job. These files remain excluded from Git.

Manual endpoints use the existing bounded queue, loopback/origin protection,
restoration limiter, verified MP4 streaming and cancellable ZIP exports:

| Endpoint | Purpose |
|---|---|
| `POST /api/manual-jobs` | Same authorized multipart source input as the AI page; no model fields needed |
| `GET /api/manual-jobs/{id}/ranges` | Prepared source duration and saved explicit ranges |
| `POST /api/manual-jobs/{id}/render` | `{ "clips": [{ "start": "0:45", "end": "1:25" }], "settings": { "strategy": "Fit" } }` |
| `GET /api/saved-manual` | List saved manual jobs |
| `POST /api/saved-manual/{id}/restore` | `{ "restoreVideos": false }` for editing, or `true` for verified MP4s |
| `GET /api/manual-system/status` | Manual tool/size/duration readiness, without checking AI models |

Existing `/api/jobs/{id}` status/cancel/clips/download-all routes work for manual
jobs too. Their snapshots include `isManual: true`; AI-only operations require an
actual transcript and cannot analyze a manual job.

Verified with 221 passing NUnit tests and 23 real Chrome/API/FFmpeg acceptance
checks, including exact ranges, both framing modes, preview playback, ZIP downloads,
restart restoration and cancellation recovery. Acceptance runs used an unavailable
Ollama address and missing Whisper executable to confirm manual processing does not
depend on either. Test sources/storage were isolated from user media.

## Local dependencies

Portable dependencies were explicitly downloaded during Phase 2 development and remain
in ignored local folders: FFmpeg/ffprobe 9.1 essentials, whisper.cpp 1.7.6 CPU binaries,
yt-dlp 2026.10.26, Deno 2.9.8, and the multilingual Whisper tiny model (~75 MB).
`appsettings.json` points to those tools and defaults to tiny. No system-wide installation
was made. Phase 3 explicitly added portable Ollama 0.40.17, `qwen3:1.7b`
(approximately 1.36 GB), and the verified default `qwen3:4b` (approximately 2.50 GB).
These ignored files are not part of source control; another
machine must set them up explicitly. Optional Whisper base/small models need setup.

Missing dependencies appear in the UI and cause affected processing jobs to fail with
clear errors. Local upload/transcription does not need yt-dlp/Deno or Ollama; clip analysis
does require Ollama and an installed local model. The app never runs installation
or model-download commands.

1. **FFmpeg:** get a Windows build from links at https://ffmpeg.org/download.html.
	  Use a build with H.264, AAC, and libass (ASS captions) support. Set `FFmpegPath` and `FFprobePath`.
2. **yt-dlp:** follow https://github.com/yt-dlp/yt-dlp#installation and configure `YtDlpPath`.
	  Install https://deno.com/ and set `DenoPath` for the recommended JavaScript runtime.
   Only authorized, finished public/unlisted, non-DRM videos are supported.
3. **whisper.cpp:** follow https://github.com/ggml-org/whisper.cpp for Windows build/release instructions.
   Configure the `whisper-cli.exe` path. Explicitly download a compatible GGML model using that project's
   model instructions, place it in `Clipping\models`, and configure its path in `WhisperModels`.
	  Use multilingual tiny/base/small models rather than `.en` models for multilingual input.
   The CLI must support `--output-json-full`, `--max-len`, and `--split-on-word`.
4. **Ollama (Phase 3):** install from https://ollama.com/download/windows and run it locally.
	 Explicitly download a **local**, not cloud, model, for example `ollama pull qwen3:4b`.
   Model downloads can be several GB. Set `OllamaModel` to the installed name shown by `ollama list`.
   The HTTP address must be loopback; no remote/cloud fallback is supported.

Executable checks use argument lists without a shell, bounded output draining, and timeouts.
Paths are server configuration only and are never returned by public API responses.
Only the selected default Whisper model is required for the overall readiness indicator;
missing optional configured models are listed individually.

### Download safety and limitations

Only canonical YouTube IDs are handed to the YouTube extractor. User/system yt-dlp
configuration and plugins are disabled. Metadata traffic is tunneled through a short-lived,
credential-protected loopback proxy permitting only YouTube metadata domains on HTTPS port 443.
Both the proxy and media downloader resolve, validate, and connect to the same public IP
addresses; private/link-local destinations and unapproved hosts are blocked. Media URLs must
be direct HTTPS `googlevideo.com` playback URLs. Up to three redirects are followed
manually, validating every destination against the same HTTPS host/path/port restrictions.
Each connection still resolves, validates and pins a public IP; automatic redirects remain
disabled. Missing/unapproved destinations and longer redirect chains fail explicitly. FFmpeg receives
only local files with a `file,pipe` protocol whitelist.

Separate video/audio streams are downloaded within one combined size budget and remuxed
locally into MKV without re-encoding. Live/upcoming, private/login-required, DRM, HLS-only,
and unsupported streaming formats fail explicitly. No cookies, credentials, access bypass,
or external downloader is used. Platform changes/expired URLs may require updating yt-dlp;
no insecure or authentication-bypassing fallback is provided. The user verified a real
YouTube download and its 112-segment transcript during Phase 2 acceptance.

### Hardware

Whisper tiny/base/small and smaller quantized Ollama models are suitable starting points for
limited hardware. Larger models require more RAM/VRAM and disk space; CPU inference and
1080×1920 video encoding may be slow. Begin with a short video, monitor memory, and choose
models that fit your machine. CPU is the default (`WhisperUseGpu=false`). Set GPU use only
when your whisper.cpp build supports it. AI timestamps/transcription are estimates and
must be reviewed, especially for quiet speech, mixed languages, and chunk boundaries.
On this 15.6 GiB RAM machine, the CPU-only 4B selection took about four minutes for
a 75-second video. Tiny Whisper is much faster. The 1.7B model failed grounding checks
on that video; it remains selectable, but 4B is the default because it passed validation.

## Configuration

Edit `Clipping\appsettings.json` and restart. Relative paths are resolved against the project content root.
Windows absolute paths in JSON need escaped backslashes, e.g. `C:\\Tools\\ffmpeg\\bin\\ffmpeg.exe`.
Environment overrides use double underscores, e.g. `$env:Local__FFmpegPath = 'C:\Tools\ffmpeg\bin\ffmpeg.exe'`.

| Setting (`Local:` prefix) | Purpose |
| --- | --- |
| `FFmpegPath`, `FFprobePath`, `YtDlpPath`, `DenoPath`, `WhisperPath` | Executable paths or PATH command names |
| `OllamaAddress`, `OllamaModel` | Local HTTP server and installed local model name |
| `WhisperModels`, `DefaultWhisperModel` | Model name/path map and default selection |
| `StorageDirectory` | Private input directory, outside `wwwroot`; default `data` |
| `MaxUploadBytes` | Maximum video size; default 512 MiB |
| `MaxJobs` | Retained jobs limit; default 100; background queue capacity is 16 |
| `RetentionHours` | Terminal/input-ready retention, 1–168 hours; default 24 |
| `ToolTimeoutSeconds` | Dependency executable-check timeout, 1–60 seconds |
| `MaxVideoDurationSeconds` | Maximum source duration, up to four hours; default 14400 |
| `ProcessTimeoutSeconds` | FFmpeg/Whisper timeout per invocation; default 1800 |
| `DownloadTimeoutSeconds` | Entire metadata/download/merge timeout; default 900 |
| `TranscriptionChunkSeconds` | Core chunk duration, 10–1800 seconds; default 600 |
| `ChunkOverlapSeconds` | Context on each side, default 2; less than half a core chunk |
| `WhisperThreads`, `WhisperUseGpu` | CPU thread count (default 4) and optional GPU |
| `RenderThreads` | FFmpeg H.264 encoding threads, 1-64; default 4, CPU-only |
| `WhisperLanguage` | `auto` or a whisper.cpp-supported language code, e.g. `en`, `bg` |
| `OllamaTimeoutSeconds` | Each Ollama request deadline including response reading; default 600 |
| `SelectionWindowCharacters` | Full prompt character budget per overlapping analysis window, including ranges, schema and instruction/retry headroom; default 16000 |
| `OllamaContextSize`, `OllamaOutputTokens` | Model context/output token limits; defaults 16384/4096 |
| `ClipSelection` | Defaults: 3 clips, minimum 15, maximum 60, preferred 30 seconds |

Multipart overhead allowance is 1 MiB. Uploads are buffered by ASP.NET Core and then streamed
to private storage; ensure enough temporary disk space. Model/executable paths and storage cannot
be changed through the browser. Clip duration/count and local model are editable in the
browser. All durations must be finite and 5–180 seconds, with minimum <= preferred <= maximum;
clip count is 1–10. Crop strategy and positions are chosen per job before rendering.
Caption style is selected in the same per-job render form; invalid styles fail explicitly.

**Restart behavior:** all job tracking is lost on restart. Files for jobs from the current run
are cleaned up every minute after retention expires. Prior-run orphan folders are not automatically
deleted; with the app stopped, remove only identified, no-longer-needed job folders inside the configured
storage directory. Saved transcripts with one supported `source.*` file can be restored
through the browser. Restore validates fixed filenames, GUID directories, transcript
timestamps/size, and rejects filesystem links. **Restore saved suggestions** additionally
validates candidate metadata, IDs, source ranges, exact timestamps, non-overlap and
grounded quotes; it skips Ollama. Invalid/missing suggestions fail explicitly without
creating a tracked job; use transcript-only restore to analyze again instead.
Existing MP4 batches remain on disk after restart but are not loaded into tracking yet;
restore suggestions and render again, or open the prior MP4 directly from the data folder.
Failures/cancellations before transcription clean their files immediately. Analysis
failures and cancellation after transcription retain the source/transcript. Cancellation
hides them from the tracked API; files expire on the normal schedule. Audio/chunk files
are removed after transcription; source video, `transcript.json`, successful
`candidates.json`, `renders.json`, and verified render batches (MP4 and optional ASS files)
remain until retention expires.
Reanalysis clears tracked candidates and rendered outputs;
the previous candidate file is replaced atomically only after successful analysis.
Rerendering clears tracked videos; successful batches get unique generation IDs and the
latest manifest is atomically replaced. Previous verified batches are retained until job
cleanup, so repeated renders use additional disk space. Failed/cancelled partial work is
deleted; source/transcript/suggestions and prior verified batches remain available on disk.
Allow roughly 115 MB per hour
of input for temporary 16 kHz mono PCM, plus the source and download/merge copies.

### Timestamp handling

Audio is aligned/padded to the source timeline. Audio chunks contain optional context overlap
and are processed sequentially (one job at a time). Whisper is asked for word-oriented segments
and full token JSON. Spoken-token offsets in milliseconds are converted to original-video seconds;
punctuation/special-token overhang is excluded. Invalid or unordered spoken timestamps fail.
Shared overlap phrases determine a single stitching seam to avoid duplicate/lost words;
unmatched speech or unavoidable timing overlap is reported in transcript `warnings` and the UI.
No word timestamps are fabricated by dividing sentence durations. Empty speech output fails
with guidance rather than claiming a completed transcript. Models can still hallucinate or
misrecognize speech; tiny is fast but less accurate than larger models.

## API and manual verification

| Endpoint | Behavior |
| --- | --- |
| `GET /api/system/status` | Dependency/configuration status (cached for 30 seconds) |
| `POST /api/jobs` | Multipart input, returns 202 and a status Location |
| `GET /api/jobs` | Retained job snapshots (no filesystem paths) |
| `GET /api/jobs/{id}` | Snapshot or 404 |
| `POST /api/jobs/{id}/cancel` | Cancel/discard job, or 409 for a terminal job |
| `GET /api/jobs/{id}/transcript` | Timestamped transcript JSON, 409 if not ready, 404 if unknown |
| `GET /api/saved-transcripts` | Fixed saved artifact IDs and metadata, no paths |
| `POST /api/saved-transcripts/{id}/restore` | Restore saved transcript, 202; 409 if already tracked |
| `POST /api/jobs/{id}/select-clips` | Queue analysis/reanalysis, 202; 409 unless idle with transcript |
| `GET /api/jobs/{id}/candidates` | Validated suggestions JSON, 409 if unavailable |
| `POST /api/jobs/{id}/render` | Queue CPU rendering, 202; 409 unless idle with suggestions |
| `GET /api/jobs/{id}/clips` | Verified render generation, crop settings and clip metadata; 409 if unavailable |
| `GET /api/jobs/{id}/clips/{clipId}/download?generation={generationId}` | Current-generation MP4 attachment, HTTP ranges enabled |
| `GET /api/jobs/{id}/download-all?generation={generationId}` | Current-generation MP4 ZIP attachment; `validateOnly=true` checks readiness without preparing an archive |

POST fields: exactly one file (`video`) or `youtubeUrl`, `authorized=true`, optional
`ollamaModel`, `whisperModel`, `numberOfClips`, `minClipDurationSeconds`,
`maxClipDurationSeconds`, and `preferredClipDurationSeconds`. Restore/analysis POSTs use
JSON with the same model/clip fields (no Whisper field). Poll job status; SSE is unnecessary.
Restore accepts optional `restoreCandidates: true` to load saved suggestions, or
`restoreVideos: true` to restore both suggestions and the latest verified render batch. Render POST
uses `{ "strategy": "Center", "horizontalPosition": 0.5, "verticalPosition": 0.5 }`.
Optional `captions` is `{ "enabled": true, "fontFamily": "Arial", "fontSize": 64,
"textColor": "#FFFFFF", "highlightColor": "#FFFF00", "position": "Bottom" }`.
Supported fonts: Arial, Segoe UI, Verdana; sizes: 32-80; colors: six-digit RGB hex;
positions: Top, Center, Bottom. Omitted/null captions preserve uncaptioned rendering.
Strategy is `Center` or `Manual`; positions must be finite numbers in [0,1]. The MP4
endpoint accepts `preview=true` for inline playback without attachment disposition.
Unknown IDs or obsolete generations return 404; a missing/unsafe MP4 returns 410 with
guidance to render again. API responses never expose private filesystem paths.

```powershell
curl.exe http://localhost:5010/api/system/status
curl.exe -F "video=@C:\Videos\example.mp4" -F "authorized=true" http://localhost:5010/api/jobs
curl.exe http://localhost:5010/api/jobs
```

For YouTube, paste the URL of a video you own or have permission to use in the browser.
For transcripts, expand **View transcript** on a ready job; the UI shows up to 500 segments,
and the JSON download includes every segment. The download link sits above the scrolling
transcript. Unchanged job cards stay in place during polling to preserve scroll position
and keyboard focus, even while other jobs update.

Verify a real upload reaches `ReadyForVideoGeneration` with local Ollama ready (or retains
its transcript at `ReadyForClipSelection` with an analysis error), errors appear for unsupported/empty/oversized
files and mismatched signatures, arbitrary URLs are rejected, unknown IDs return 404, cancellation
changes state, and browser requests from another origin are rejected. NUnit remains the
permanent unit-test framework. The Phase 7 suite is registered in `Clipping.slnx` and
Visual Studio Test Explorer. Earlier session-only checks below are historical evidence,
not NUnit tests.

Phase 2 validation uses disposable session-only checks, not a replacement test framework:
67 deterministic/process/fixture-download assertions and 34 HTTP/real-inference assertions passed. Original
Windows-synthesized speech videos exercised actual FFmpeg and whisper.cpp, including a short
video, forced overlapping chunks, and a 625-second video across the default ten-minute boundary.
Verified failures include missing audio, invalid containers, missing selected models, unavailable
YouTube source, active inference cancellation, cleanup, and sanitized errors. Network policy,
restricted metadata, argument safety, timeout/termination, timestamp validation, and boundary-word
regressions were checked without paid/cloud AI. Real YouTube processing was subsequently
confirmed by the user.
Combined/separate stream downloading and real FFmpeg remuxing were verified with original
local fixtures through a test HTTP handler. Chrome also verified transcript expansion,
timestamp display, the full JSON link, the 500-segment rendering limit, default model selection,
phase-specific readiness, and preservation of an expanded transcript across polling updates.

Phase 2 added `Transcription.cs`, `VideoCommands.cs`, `VideoService.cs`,
`WhisperTranscriptParser.cs`, `WhisperCppTranscriptionService.cs`, `YouTubeNetwork.cs`,
and `YouTubeDownloader.cs`. It updated `Program.cs`, `LocalOptions.cs`, `appsettings.json`,
`ProcessRunner.cs`, `Jobs.cs`, `JobStorage.cs`, `FoundationWorker.cs`, `FoundationEndpoints.cs`,
`DependencyChecker.cs`, the three frontend files, and this README. Portable binaries/model
live only in the ignored `Clipping\tools` and `Clipping\models` folders.

## Phase 3 selection and validation

The model selects IDs from precomputed sentence-aligned ranges, not invented timestamps.
C# derives exact segment indices/start/end times and enforces finite durations against the
requested minimum/maximum. Up to three preferred-duration alternatives are offered per
sentence opening. Punctuation boundaries are heuristics, not a guarantee of semantic completeness.
Every transcript segment belongs to an overlapping analysis window; oversized windows or
excessive window counts fail explicitly. The Ollama reported prompt-token count is checked
against the configured context/output budget; potentially truncated analysis is rejected.
Lower `SelectionWindowCharacters` or increase `OllamaContextSize` when that error occurs.

Each non-streaming `/api/chat` request uses a strict JSON Schema, temperature zero, and
`think=false`. Matching C# validation rejects missing/extra/duplicate fields, invalid
numbers/text, out-of-range IDs, incomplete output, and invented evidence. Verbatim opening
speech is included beside each range to help models quote accurately. Source quotes must
occur in the selected speech and hooks in its opening ten-second segment window. Overlapping
proposals are ranked by engagement score and distance from preferred duration, then C#
removes overlaps and returns chronological candidates. Fewer clips produce a warning;
zero useful validated clips fail explicitly. One corrective retry is allowed for invalid
model output. HTTP errors, timeouts, cancellation, cloud models and missing models fail
without remote fallback or automatic pulls. Responses are bounded to 2 MiB.

Phase 3 verification: 99 session-only deterministic/model-contract assertions, 29 HTTP and
real-result assertions, nine actual Chrome acceptance assertions plus a stale-candidate
cache regression check. A real saved 75.341-second,
112-segment transcript produced one validated 32.12-second suggestion using local 4B;
exact source timestamps, duration limits, quotes, non-overlap and persisted JSON were
independently checked. This is not a claim that every video yields the requested clip count.
A separate original 14.58-second speech video exercised real upload, FFmpeg, Whisper and
automatic analysis failure for a missing model, retaining its 32-segment transcript for retry.
Restore, malformed saved data/settings, missing-model retry, active analysis cancellation,
source preservation, candidate JSON, mobile layout and stable transcript scroll/focus were
checked. Persistent NUnit tests remain deferred to Phase 7; session checks are not
presented as NUnit tests.

Phase 3 added `ClipSelection.cs`, `ClipRanges.cs`, `ClipResponseSchema.cs`,
`ClipCandidateParser.cs`, `SelectionWindows.cs`, `OllamaClient.cs`, and
`OllamaClipSelectionService.cs`. It updated configuration/registration, dependency checks,
job lifecycle/worker/storage/endpoints, the three frontend files and this README.
Your existing source/transcript are preserved. Successful suggestions are saved privately
as `Clipping\data\<job-id-without-hyphens>\candidates.json`. Phase 3 itself did not render video.

## Phase 4 rendering

`IVideoGenerationService` separates job orchestration from `FFmpegVideoGenerationService`.
Jobs explicitly queue rendering at 70%, enter `QueuedForRendering` / `RenderingVideos`,
report per-clip progress, and stop at `ReadyForCaptions` (90%). Rendering failure returns
to 70% with an explicit error, ready for retry; it never deletes the saved transcript or
suggestions. Only one processing job runs at a time. Captions and ZIP downloads are not included.

Crop uses aspect-ratio-preserving cover scaling, not stretching. Source rotation metadata
and non-square pixels are normalized before the 1080x1920 crop. Center crop uses the middle
of the excess image area. Manual horizontal position 0 means left and 1 means right;
vertical 0 means top and 1 means bottom. Each position is a fraction of available crop
travel, not a source pixel coordinate. An axis with no excess area is unaffected.
Choose a crop, render, inspect the preview and rerender if needed. There is no face/speaker
tracking or source crop-overlay preview yet.

FFmpeg re-encodes the exact source range using H.264, AAC, yuv420p, square pixels, 30 fps,
CRF 20, four configured encoding threads and MP4 faststart. Audio is resampled/aligned and
padded only to the selected duration. Each output is inspected with ffprobe: it must have
one 1080x1920 H.264 video track and one AAC audio track. Audio, video and container durations
must each be within 150 ms of the selected duration to accommodate frame/audio packet
rounding. Invalid outputs are not published as successful clips.

The entire batch is staged under the private job work directory. After verification it
is moved to `Clipping\data\<job-id>\renders\<generation-id>\<clip-id>.mp4`; the latest
manifest is `renders.json`. All IDs in these directory names use the GUID format without
hyphens. GUID/revision-gated HTTP downloads serve only the current tracked batch, with
range requests for seeking. Browser polling retains unchanged cards so playback, crop
inputs, transcript scrolling and keyboard focus are not reset. Captions are not burned in.

Phase 4 verification: native Visual Studio build passed; 77 session-only contract/state
and actual FFmpeg output assertions, 47 HTTP/render/retry/cancellation/persistence checks,
and 11 actual Chrome acceptance assertions passed. Real original test media checked center,
left/right landscape, top/bottom portrait, rotation, attached-art exclusion and anamorphic
normalization using decoded image pixels. A two-second color/audio transition verified nonzero source seeking
without leading audio delay. Real failures covered invalid saved ranges/crop settings,
missing source, retry, missing rendered file, obsolete generation, and active cancellation.
The existing user video produced a verified 32.12-second MP4 without retranscription or
Ollama. Chrome decoded 1080x1920 output, played it across polling updates, downloaded actual
MP4 bytes, and verified manual controls, transcript focus/scroll and mobile layout.
The previous 99 Phase 3 regression checks also passed. No permanent NUnit suite is claimed.

Phase 4 added `VideoGeneration.cs` and updated `VideoCommands.cs`, job state/worker/storage,
saved-candidate validation and restore contracts, endpoints, dependency readiness,
registration/configuration, the three frontend files and this README. Portable tools and
models were reused; no new downloads or packages were needed.

## Phase 5 captions

Captions are opt-in on the existing rendering request. `CaptionSettings` validates font,
size, RGB colors and position; `AssCaptions` writes an ASS file per clip. FFmpeg burns the
ASS after crop/scaling during the source render, avoiding re-encoding a previously encoded
MP4. No Ollama, model download or retranscription is required for saved word-oriented data.
The result retains the settings and timing warnings. Captioned outputs stop at
`ReadyForExport` (95%); uncaptioned renders retain `ReadyForCaptions` (90%). Neither is
full pipeline completion; ZIP export is Phase 6.

Each event displays up to three words and changes the active word's color at its actual
transcript interval. Groups break at sentence endings and substantial pauses, so a short
sentence or final group can contain one word. Other words remain in the configured text
color. Silence is not filled with invented speech. Clip start is subtracted once from
original timestamps; ASS timestamps are quantized down to centiseconds (10 ms), and events
are clipped to clip duration. Overlaps are clipped at the next word start, with a warning.
Zero-duration/sub-centisecond words cannot be highlighted and are omitted with a warning.
Multi-word segments without individual timestamps fail explicitly rather than dividing
sentence duration into invented word timings. This is why word-oriented Whisper output
is required; tiny Whisper timestamps and spelling still need human review.

Text is bold with a black outline and shadow. Captions use a centered safe-area anchor at
Y=420 (top), 960 (center), or 1500 (bottom), with 90-pixel horizontal margins. Conservative
glyph-width estimates wrap groups within 900 pixels and reject single words too wide for
the selected size. The supported Windows font families are intentionally bounded; libass
uses the local font installation. Review actual output and target platform overlays,
especially for unusual glyphs or substituted fonts. No face tracking or extra motion
presets are included; the animation is the synchronized moving active-word highlight.

Transcript braces/backslashes are replaced by visual fullwidth equivalents before ASS
serialization, preventing source text from introducing subtitle overrides or newlines.
Only generated GUID `.ass` basenames reach the FFmpeg filter; the renderer uses the
private staging folder as working directory. ASS sidecars move with verified MP4 batches
and remain private on disk. MP4s remain playable with captions even without the ASS file.
Previous verified batches are retained on rerender; errors/cancellation clean partial
work while preserving reusable source/transcript/suggestions. Invalid caption style or
missing libass support produces a clear error, not a falsely successful captioned video.

Phase 5 verification: native build, 72 session-only caption timing/style/state/safety and
actual subtitle-pixel assertions, 41 HTTP/settings/persistence/download/cancellation
checks, and 13 actual Chrome acceptance checks passed. Real black-background speech-timed
fixtures verified white/yellow glyph pixels, moving highlight at successive word times,
no text during silence, top/center/bottom safe placement, custom color/font/size output,
and preserved MP4 dimensions/duration. Your saved 32.12-second clip rendered with captions
without changing its source, transcript or candidate JSON. Chrome verified opt-in controls,
accessible labels, retained settings across polling, 95% completion, playback, downloads
and mobile layout. Actual untimed sentence data failed with an explicit retryable error
and preserved source files. All 77 Phase 4 and 99 Phase 3 regression checks also passed.
Persistent NUnit remains deferred to Phase 7; session checks are not
represented as NUnit tests.

Phase 5 added `Captions.cs` and updated rendering contracts/commands/service, worker,
job states, endpoint validation, frontend, phase labels and this README. Existing tools
and fonts were reused; no new packages, models or cloud services were added.

## Phase 6 results and ZIP exports

Results appear before a collapsed suggestion/settings panel. Unchanged result cards
survive polling so playback and scroll position remain stable. Starting one preview
pauses other previews, including videos in other job cards. Individual MP4 downloads
remain available alongside **Download all MP4s as ZIP**.

ZIPs contain only the current tracked generation's MP4s, in clip order. Entries use
`short-01-<clip-guid-without-hyphens>.mp4` names rather than untrusted titles; duplicate
titles cannot collide. No source video, transcript, candidate JSON or ASS sidecar is
included. Already compressed MP4s are stored without extra compression. The service
opens and length-checks every input before writing: missing/changed files fail the
whole preparation rather than returning a successful partial archive.

At most two archives are prepared concurrently; additional preparations return 429
instead of joining an unbounded queue. Preparation is separate from downloading,
so more than two previously prepared downloads may overlap. Archives are disk-backed
in the OS temporary directory, requiring free space roughly equal to the sum of MP4
sizes plus ZIP overhead. They are deleted when response streams close; request
cancellation/errors dispose partial archives and release preparation capacity.
There is no JavaScript buffering of whole ZIPs. The browser preflights readiness and
shows errors inline, then starts a native download. Failures after preflight (for
example disk exhaustion or preparation capacity) appear in browser download handling;
check Downloads and retry rather than assuming the started download completed.
Keep the app running until transfer finishes.

Unknown/obsolete generations return 404, unavailable/cancelled results return 409,
missing/changed files return 410, and storage/permission failures are logged and return
500. The endpoint rechecks current generation/state after preparation before serving
the archive; it does not export obsolete rerender results.

**Restore saved videos** validates transcript, source, candidates, stored crop/caption
settings, manifest-to-candidate matching, safe GUID paths and MP4 lengths. ffprobe then
rechecks track codecs, 1080x1920 geometry, square pixels and clip durations before a job
is tracked. This needs ffprobe but no Ollama, Whisper or encoding. The latest batch and
stored settings are restored at 90% uncaptioned or 95% captioned. Invalid/missing
saved files produce an explicit error without tracking a falsely ready job. Restore
suggestions and render again to recover. Restoration/export leaves reusable artifacts
and prior verified render batches unchanged; existing retention rules still apply.

Phase 6 verification: native Visual Studio build, 18 session-only export-byte/capacity/
active-cancellation/cleanup/state assertions, 27 HTTP restore/export/manifest/corrupt-
media assertions and 12 actual Chrome checks passed. Single- and two-video ZIP central
directories, entry names/counts and extracted SHA256 hashes were independently checked
against original MP4 bytes, including duplicate titles. Chrome decoded saved videos,
completed a native ZIP download, preserved playback across polling, paused competing
previews across cards, fit the mobile viewport and displayed missing-file export errors.
All 72 Phase 5 timing/style/state and actual caption-pixel regressions also passed.
Persistent NUnit wiring remains Phase 7; these disposable session verifiers are not
represented as NUnit tests.

Phase 6 added `ClipExportService.cs` and updated registration, restore contracts,
storage, lifecycle, endpoints, dependency labels, frontend and this README. Existing
tools/models were reused; no new packages, cloud services or model downloads were added.

## Phase 7 quality and reliability

`tests\Clipping.Tests\Clipping.Tests.csproj` is the single permanent C# NUnit project,
referencing the actual application and registered in `Clipping.slnx`. It lives outside
the web project's default file globs. NuGet restores test tooling only; no runtime AI
packages or model downloads were added. Use Visual Studio **Test > Test Explorer > Run
All**, or run from the solution root:

```powershell
dotnet test .\Clipping.slnx
dotnet test .\tests\Clipping.Tests\Clipping.Tests.csproj --filter "TestCategory=Unit"
dotnet test .\tests\Clipping.Tests\Clipping.Tests.csproj --filter "TestCategory=Integration"
```

The 141 tests include 122 deterministic unit cases and 19 isolated integration cases.
Unit tests cover schema/property/type validation, source-grounded quotes and timestamps,
precise duration limits, file signatures and URL/model validation, job state/retry/
cancellation/queue behavior, safe invariant FFmpeg arguments, output verification and
ASS timing/highlighting. They need no AI server, media tools or real source files.
Integration tests use owned GUID temporary directories and the real ASP.NET pipeline
with a fake process runner; they verify restore validation, ranged MP4/ZIP response
bytes, changed files, generation gating, concurrent restore rejection/cancellation and
atomic storage/cleanup. Windows process tests use built-in PowerShell to verify actual
stdout/stderr draining, output limits, useful errors, timeouts and owned-process
termination. These six Windows-only process cases are skipped on non-Windows hosts;
this application's supported environment is Windows. Tests do not bind a real HTTP
port, contact Ollama or modify `Clipping\data`. Test build/restore outputs remain available
for Test Explorer.

Reliability/resource improvements:

- At most two saved restorations run concurrently, with no waiting request queue.
  Extra requests return logged HTTP 429 errors with retry guidance. This also bounds
  expensive ffprobe checks across restore requests; checks within each restore remain
  sequential. Request cancellation kills an active check and releases the slot.
- ZIP preparation links request and job cancellation. Cancelling/discarding a job
  interrupts active preparation, deletes its partial ZIP and returns 409 when the
  caller is still connected. Cancelling a browser transfer also closes/deletes its
  temporary archive. Completed native transfers are not a new tracked job stage.
- Individual MP4s are opened/pinned before serving, with the same byte-length and
  current-generation checks as ZIP exports. Changed/missing files fail explicitly
  instead of streaming a falsely verified result; seeking still uses HTTP ranges.
- Non-object/incomplete Ollama chat envelopes and malformed model-list records now
  produce explicit validation errors rather than unexpected property-access failures.
  Chat validation still permits only one corrective retry. Invalid expected durations
  cannot bypass MP4 verification through NaN comparisons.
- Existing single-worker processing, four-thread encoding, bounded local AI response
  sizes, process deadlines and cleanup remain in place. No speculative GPU tuning,
  model switch, new downloads or architecture rewrite was introduced.

Verification: native Visual Studio build and Test Explorer passed all 141 tests; the
exact saved-solution CLI command also passed all 141. A fresh upload of a copy of the
existing 75.341-second source ran through real Whisper tiny, local `qwen3:4b`, clip
validation, captioned FFmpeg rendering, individual MP4 and ZIP downloads. Ten real
pipeline checks passed; the selected clip was 39.96 seconds within the requested
15–40-second limits, and the run took approximately 35 seconds on this machine.
Independent ffprobe inspection checked 1080x1920 square-pixel H.264/AAC and audio/video
duration tolerances; ZIP entry names/count and SHA256 matched the MP4 exactly. This
single observed runtime is not a guarantee or a comparative speedup claim. Original
source bytes were unchanged. The complete pipeline deliberately ends at the existing
95% ready-to-export state with captions rather than inventing a tracked download stage.
Twelve actual Chrome checks also passed after the Phase 7 changes with Ollama stopped:
saved-video restore and decoding, native ZIP downloading, stable polling playback,
mutually exclusive previews, mobile layout and actionable missing-file errors.
The previous 99 session-only local-model contract checks passed as regressions too.

Files added: `tests\Clipping.Tests\Clipping.Tests.csproj`, `TestData.cs`,
`ClipSelectionTests.cs`, `InputAndTimestampTests.cs`, `JobLifecycleTests.cs`,
`VideoAndCaptionTests.cs`, `OllamaContractTests.cs`, `ApiReliabilityTests.cs`,
`ExportAndStorageTests.cs`, and `ProcessRunnerTests.cs`. Files updated: `Clipping.slnx`,
`Program.cs`, `FoundationEndpoints.cs`, `OllamaClient.cs`, `OllamaClipSelectionService.cs`,
`VideoGeneration.cs`, `DependencyChecker.cs`, `wwwroot\index.html`, and this README.

All seven development phases are implemented.
After Phase 7, a real YouTube download exposed a normal HTTP 302 CDN redirect that
the original media downloader rejected. `YouTubeDownloader.cs` now follows at most
three manually validated HTTPS `googlevideo.com/videoplayback` redirects while
retaining public-IP pinning, timeouts, size limits and access restrictions. Added
`YouTubeRedirectTests.cs` with 19 isolated regression cases covering successful
redirects, relative URLs, hop limits, blocked destinations and unchanged HTTP 403
handling. The permanent suite now contains 160 tests (122 unit, 38 integration).
Retry the original video after restarting the app to validate its actual CDN route;
the isolated regression does not claim every public YouTube video is downloadable.

A subsequent HTTP 200 download was interrupted by a remote connection reset during
body reading. Each media stream now gets at most three attempts, restarting only the
failed stream from scratch after one- and two-second delays. Attempts share the original
download timeout, redirect validation and combined video/audio size limit. Partial files
are deleted, and declared Content-Length must match the downloaded bytes before merging.
Transport failures, empty streams and truncated bodies are retried; access-denied HTTP
responses and local disk failures are not. Exhaustion reports an explicit interruption
error with retry/local-upload guidance. Five additional regression cases verify recovery,
retry exhaustion, truncated HTTP 200 data, disk failures and cancellation. The suite now
contains 165 tests (122 unit, 43 integration), including 24 downloader regression cases.

A dense 429-word transcript subsequently exceeded the analysis window because repeated
JSON property names consumed the character budget before the required temporal overlap
could fit. `SelectionWindows.cs` now emits compact rows in the order
`[index, startSeconds, endSeconds, text]`; `OllamaClipSelectionService.cs` declares those
column names once in the prompt. No words, timestamps or indices are dropped, and range
validation, overlap and model-context limits remain unchanged. The exact saved transcript
fits one 10,645-character window under the existing 16,000-character limit, with 69
eligible 15–60-second source ranges. Its saved bytes were unchanged. Three new unit
cases in `SelectionWindowTests.cs` cover dense words, full multi-window coverage/overlap
and explicit rejection of genuinely insufficient budgets. All 168 permanent tests
(125 unit, 43 integration) and 99 earlier model-contract regression checks passed.
This verifies window construction, not the quality or success of a new model inference.
After restarting, restore the saved transcript and retry analysis with `qwen3:4b`;
do not submit the URL again or retranscribe to resolve this window error.

The same saved transcript then exposed model-generated quotes that did not exactly
match source speech. Model selection now returns only `rangeId`, title, description,
reason and score. C# derives `openingHook` and `sourceQuote` from the selected range's
first-ten-second speech, bounded to 300 Unicode code points. The existing full candidate
validator still checks those quotes, source timestamps, sentence boundaries and duration.
Saved candidate JSON and its validation contract are unchanged; model-supplied quote
fields are rejected rather than silently accepted or corrected. These fields represent
actual opening speech, not a separately AI-written hook. Titles/descriptions/scores
remain model estimates requiring review.

Eligible ranges now contain IDs, inclusive segment indices and durations only; their
speech/timestamps are already present in the complete compact transcript. Removing
repeated opening speech avoids unnecessarily filling the context budget. No context
guard, transcript coverage or grounding check was relaxed. A real `qwen3:4b` run on the
exact 429-segment saved transcript succeeded with one 28.04-second independent clip
(source 0.04–28.08), passing the full saved-candidate validator with original transcript
bytes unchanged. Fewer than three independent clips is disclosed rather than fabricated.
Six new tests cover quote derivation, Unicode limits, strict model fields/ranges and
the actual chat schema/prompt. The permanent suite now has 174 tests (131 unit,
43 integration). Retry analysis after restarting/restoring the transcript; no new
model download, YouTube download or transcription is needed.

Known limitations remain intentional:
AI/Whisper output requires human review; transcript word timing can be approximate;
center/manual crop has no face tracking; active tracking is lost on restart and restored
from saved artifacts; prior render batches consume disk until cleanup; YouTube support
depends on upstream extractor/platform behavior; and failures after ZIP preflight are
reported by native browser download handling. No universal quality, language, runtime
or coverage-percentage guarantee is claimed. Future enhancements require a new request.
