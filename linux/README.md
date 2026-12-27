# Hollow Knight Vision on Linux

The Linux command-line host uses the shared .NET vision and receiver code. It supports window capture on Xorg and XWayland, ONNX inference, labeling and dataset export, route and Atlas recording, recorded input replay, and the observation encoders for Hacker and Gameplay Gym. The desktop adds live preview, labeling, model training and review, modded-game input, recorded input replay, live policy playback, Gameplay mapping, and interactive Hacker Atlas editing.

## Build and check

Install the .NET 8 SDK, Python 3, `libX11.so.6` and `libXcomposite.so.1` (`libx11-6` and `libxcomposite1` on Debian). The desktop also uses `libice6`, `libsm6`, and `libfontconfig1`. From the repository root:

```sh
linux/build-linux.sh
vision="$PWD/linux/artifacts/linux-x64/hollow-knight-vision"
"$vision" --help
"$vision" --model-probe "$(dirname "$vision")/models/shared-object-model"
```

Launch the native desktop with `"$(dirname "$vision")/hollow-knight-vision-desktop"`.
Select **Capture frame** to freeze the latest game image in **Labels**, or use
the saved frame list to open existing evidence. Label boxes drag and resize
against the frozen pixels. With a connected receiver that supports pause,
**Capture frame** waits for the game to confirm its pause before freezing a
fresh image. Switching workspaces releases that pause. If the game was already
paused manually, resume it from **Controls**.
In **Labels → Recent frames**, open any of the
last 64 captured frames or browse recent saved labels. Enable **Object
detections** in **Live** to include predictions when available. Opening a
capture with predictions saves a draft. Review its boxes before training or
exporting a dataset. Frames without predictions stay in the editor until
saved. The picker also works after the game closes.
The **Models** workspace exports gameplay datasets,
trains or continues an ONNX run with the local detector environment, reviews
saved predictions, and activates a selected model. It also imports and exports
portable training libraries with the same format used on macOS and Windows.
Bundles with custom object classes carry the catalog alongside the labels.
Use a Vision build that supports bundle version 6 on both machines for these
libraries. Earlier bundles can still be imported and preserve the local
catalog.
**Models → Model summary…** shows label coverage by class, held-out mAP50
across completed runs, and the false detections and missed objects for the
selected run and split. Browse errors on the saved dataset images and open
the corresponding current labels when the example is in this library.
**Models → Versions…** switches among saved ONNX restore points or returns
to the default detector selection. Saved versions work without their original
run directory. Selecting a shared version also chooses its checkpoint for
the next detector training run.
**Models → Objects…** shows positive reference crops for each detector class,
including custom classes. Star a screenshot to use its crop in the review
legend. Open the full screenshot to edit the selected box.
**Models → Screenshots…** browses the saved gameplay label library in capture
order. Highlight a class to inspect its boxes, open the labels for repair, or
delete a screenshot and its annotations after confirmation. Both views work
while the game is closed.
The desktop uses the same
support library as the command-line trainer. Pass `--support /path/to/library`
to open a separate library.

Use **Launch game…** in **Live** or **Controls** to select **Normal** for a
stock installation or **Modded** for an installation with the Vision receiver.
Leave the path blank to search the usual Steam and `~/Games` locations, or
choose the native `hollow_knight.x86_64` executable. Enable **Launch a standalone
copy without Steam** for a licensed standalone installation. Vision reuses a
running game from the selected installation and leaves a different game on the
same display open. To start from a terminal, pass `--game-mode normal` or
`--game-mode modded`, optionally with `--game-path PATH` and `--standalone`.
Starting Vision without a game selection leaves its offline workspaces available.

Open **Live → Stencil detection…** to inspect the menu anchors, selected
option, selector search regions, and Gameplay HUD on the frame Vision
analyzed. The viewer reports checked save slots and marks held HUD evidence.
With the game closed, choose **Open PNG…** or use **Inspect reference** from
**Stencils…** to check a saved frame with the current stencil library.

**Stencils… → Reset stencils…** archives the menu and Gameplay HUD
references plus the local HUD and menu selector calibration. It keeps the
selected language and gameplay training library. **Live → Factory reset…**
archives the active Vision library's datasets, checkpoints, atlases,
notebooks, and preferences, then closes Vision. The installed Python, OCR,
and Ollama runtimes stay available for the fresh library. Both actions show
the backup location under the selected library's sibling
`HollowKnightVision Backups` folder. Backups retain their directory layout
and can be opened separately with `--support BACKUP_DIRECTORY`.

In **Controls**, select **Connect receiver**, then click the preview to send
keys and pointer events to the modded game. Use **Focus game** to bring the
captured Hollow Knight window forward and play directly with native controls
in a stock or modded game. **Pause game** holds the mod's
pause lease until you resume or disconnect. **Record input** captures the
start checkpoint, key transitions, telemetry, and normalized frames into
`input-paths-v1` in the support library. **Open path** also accepts an existing
input-path JSON. **Replay path** restores its start checkpoint when present,
waits for stable visual tracking, and saves the resulting path and frame
archive. Right-click **Replay path** to choose **Record full replay** or
**Stop when tracking diverges**. The latter requires a start checkpoint.
Both modes compare visual camera estimates with the receiver's matching
rendered frames and record the first sustained divergence. Replays use
isolated Gameplay Atlases and save an evaluation report under
`replay-atlases-v1` in the support library. Open the last report from the
same menu. Short runs may finish with too few matched frames to judge tracking.

Choose **Replay batch…** from that menu to run 1–100 repetitions of a
recording with a start checkpoint, up to 24 hours of recorded input in total.
Each run restores the checkpoint and saves its own evaluation and frame
archive. In **Record full replay**, the batch continues after tracking
diverges. **Stop when tracking diverges** and **Stop replay** end the batch
and keep any partial recording. **Open replay report** opens the batch
summary with a report path and outcome for each run.

To compare live replay traces with the game closed, pass the original recording
and each replay's saved input path to the packaged analyzer:

```sh
python3 "$(dirname "$vision")/diagnostics/analyze-input-paths.py" \
  "$original_recording" "$first_replay" "$second_replay" > comparison.json
```

New Linux traces identify the packaged build and fingerprint the game, mods,
capture executable, detector, and stencil inputs used for each replay. The
analyzer groups traces with the same recorded build and inputs. It retains
individual outcomes and rejects interrupted runs or runs whose inputs changed
during playback. It uses the same 50 ms input timing gate as the Mac tool.

Use **Step 1s** on a recording with a start checkpoint and recorded poses
to check tracking one second at a time. Each controlled game tick needs a
matching rendered frame, at most 5 px of camera error, and at most 33.33 ms
of tracking computation. A failed step keeps the last accepted boundary
for a retry. The receiver keeps the game paused between steps. **Leave steps**
resumes it. Right-click **Step 1s** to start a fresh step session or open the
reports and saved boundaries in `tracking-steps` under the support library.
Step replay requires a mod receiver with controlled-frame and scene-mask
checkpoint support.

Select an input path and choose **Review frames** to scrub its saved images
with the game closed. **Label frame** opens the displayed image in **Labels**.
Frames labeled from the same recording share a capture group in the dataset.
In the frame reviewer, **Replay tracking** runs recorded pixels and masks
through the camera and atlas pipeline while the game is closed. Choose the
original vision schedule or replay all saved images. The timeline reports
camera position, ground verification, and recovery state for each replayed
frame. **Open report…** accepts a saved `report.json` for the same recording
with its `frames.jsonl` beside it. New reports and reconstructed worlds are
saved under `tracking-replays-v1` in the selected support library.

Use **Score replay** after generating or opening a tracking report. Vision
matches published camera positions to the original recording's rendered-frame
markers and receiver telemetry. The result shows matched sample coverage and
camera error in pixels. Scores with no exact telemetry matches report missing
evidence. The full JSON, including the reference origins and rejected matches,
is saved under `tracking-replays-v1/scores` in the selected support library.
To score a report copied from another machine, keep its visual input-path
trace and `world-snapshot.json` beside `report.json` and `frames.jsonl`.

The Linux package includes the same scorer as Windows and macOS. It uses
Python 3 and runs with the game closed.

```sh
python3 "$package/diagnostics/score-visual-replay.py" --reference "$recording" \
  --replay "$replay_directory"
```

For comparisons where matched-frame coverage changes, add
`--reference-origins "$baseline_score"` to use the saved origins from the
baseline score for the same recording.

Open **Live → Ground diagnostics…** to review the source image, edges, filter
response, candidate runs, and cleaned floor segments from the shared terrain
detector. Freeze the view to compare stages on one frame, or open a gameplay
PNG with the game closed. **Review frames → Inspect ground…** uses the saved
mask geometry and detector tuning when that exact frame has recorded inputs.
The window identifies which inputs it used and reports the surviving floor
segments without editing authored Atlas terrain.

To save the live tracker's exact source frames or solver inputs, launch the
Linux desktop with one or both audit options:

```sh
hollow-knight-vision-desktop --ground-audit-directory="$PWD/ground-audit" \
  --ground-raw-audit-directory="$PWD/ground-raw"
```

Start **Gameplay Atlas → Map live** or replay a recording with a saved start
checkpoint. The image audit saves PNGs with exclusions, detected floor spans,
patch rectangles and camera measurements. The raw audit saves solver luma
and periodic relocalization feature banks. Both include capture timestamps
and generations in the same format as Windows. The image stream runs at up
to 10 Hz and raw output is capped at 6,000 samples per launch. If both paths
point to the same directory, raw samples go in its `raw` subdirectory.
`HKV_GROUND_AUDIT_DIRECTORY` also enables the image audit. Stopping mapping
or finishing replay flushes pending audit samples. When recording a route,
the capture timestamps and generations link audit samples to the saved images.
Live replay traces also save the published camera positions, tracking timings,
and rendered frame markers used to compare the run with receiver telemetry.

**Ground viewer…** in either Atlas shows the ground and enabled route overlays.
While **Gameplay Atlas → Map live** is running, it also shows the exact frame
used for camera tracking. Click a marked patch or choose a ground line to
review the saved texture reference. Use the slider, arrows, or mouse wheel to
move along the line. A black cell marks a missing patch. **Freeze frame** holds
the paired capture and reference strip during review. Saved Atlas worlds
retain their geometry for offline viewing.

Choose **Record demo** during gameplay to collect observations for bot
training. In a stock game, use **Focus game** and play with the default
arrow, Z, and X keys. Vision samples the game keyboard only while its window
has focus. With the mod receiver connected, play from the preview. Vision
records the input path and can save both Gameplay and Hacker clips from the
same run. The Hacker clip needs matching receiver telemetry and authored
terrain. **Stop demo** publishes usable clips to the **Bot** workspace.

In **Bot**, choose the observation domain, select a demonstration, and open
**Review clip**. Play the timeline, scrub to a time, or step frame by frame.
Vision shows the recorded buttons and available observation overlays for the
displayed frame. Imported clips can be reviewed from their saved stills when
the original frame archive is unavailable. The game can stay closed. Use
**Delete clip** to remove a clip after confirmation. Paired clips retain any
replay they still share.

Select **Gameplay** or **Hacker**, then **Play bot** in a running gameplay
scene. Vision loads the active verified checkpoint for the selected domain,
or uses the bundled playing policy. Gameplay reads the captured image and the
active detector. Hacker matches captured frame markers to mod actors and needs
the library's `world-ground-lines-v2.json` authored ground. Disconnect the
desktop receiver before starting a command-line Gym or replay session.

After a run, **Bot → Evaluations** opens the evaluation browser. Review saved
Gameplay, Hacker, and Thinking runs or open an exported evaluation folder with
the game closed. The timeline shows the source frame, the observation and
wall-contact evidence measured for that frame, and the input sent to the game
as of that frame. New runs also show the policy's choice and whether it was
queued for sending. The browser includes interrupted evaluations.
The archives live under `bot-v1/evaluations` and stay separate from training
demonstrations. Use
`python3 training/BotPython/bot_audit.py inspect ARCHIVE` to check frame coverage and
the frozen terrain reference, or `export ARCHIVE --output DIRECTORY` to copy
verified evidence for a review.

### Hacker Atlas

Choose **Atlas → Map live** for a modded game. You can move through rooms in
the **Controls** workspace while mapping continues. Vision autosaves the
current map in the local library. To work offline, use **Open** with a Windows
Hacker Atlas ZIP, a macOS `hacker.json` with its adjacent PNG tiles, or an
input-path JSON with its adjacent `frames-…` directory. You can also open a ZIP
of the macOS archive folder. Older Mac rooms without a terrain calibration
are visible immediately and can be calibrated by mapping the room live.
The recorder must have saved exact frame markers and matching receiver
telemetry for the rooms you want to rebuild.

Use **Edit terrain** to draw or adjust floors, walls, spikes, and doors. Use
**Edit path links** to connect two floors, and **Set objective** to select a
path point for the Hacker bot. Terrain and links save directly to
`world-ground-lines-v2.json` and `atlas-path-connections-v1.json` in the
support library. Use **Save copy** to share the raster and room placement as a
separate ZIP.

Choose **Save for Mac…** to export a named macOS Hacker Atlas state. On the
Mac, extract the ZIP and place its UUID-named folder in
`~/Library/Application Support/HollowKnightVision/hacker-atlas-v1/states`.
The state appears in the Hacker Atlas state's list under the ZIP's base name.
Use a Gym training bundle to share the authored ground, links, and waypoints.

Choose **Waypoints** in the Atlas tool picker. **Add waypoint** places a
numbered pin on an authored floor or its raised walk path. Select a pin on
the map or in the waypoint list to move or remove it. Vision saves pins in
`atlas-waypoints-v1.json` in the same world-coordinate format as macOS and
the Gym waypoint trainer. You can edit pins with the game closed.

During connected modded gameplay in the selected pin's room, choose **Seek**
to run the bundled Traverse batch 202 movement policy. Selecting or moving
a pin during a seek updates the destination. **Stop** releases the controls.
A seek also releases control when the Knight reaches the pin on the ground
or when the window, room, or receiver changes. Saved Hacker evaluations
identify the destination, policy, controls, and outcome.

During modded gameplay, **Controls → Player tools** can read and apply health,
lifeblood, mana, and geo, toggle invincibility, randomize those counters, or
restore enemies. The receiver must advertise player operations. The
**Randomize after saving gameplay labels** preference is opt-in and applies
only when connected to an idle gameplay session.

**Reset room** uses the receiver's room-reset capability to return to the
entrance and restore the room. After confirmation from the receiver, Vision
starts new active maps. The previous Gameplay world stays in its existing
directory, and a nonempty Hacker Atlas is saved under
`hacker-atlas-v1/room-reset-backups`. Both locations appear in the result.

The command line can rebuild a map and inspect its authored paths with Steam
closed:

```sh
"$vision" --rebuild-hacker-atlas "$recording" "$archive" --support "$support"
"$vision" --inspect-atlas-road "$archive" --support "$support"
```

### Gameplay Atlas

Open **Atlas → Gameplay Atlas** while playing, then choose **Map live**. This
map uses the captured image, object detector, and visual camera tracker.
Play in the game window while the mapper runs. Vision samples game keys only
while that game window owns keyboard focus. This supports the
camera tracker’s movement checks for a stock game. Measured frames and the
world graph save under `gameplay-atlas-v1/live-world` in the support library.
**Record route** saves the source images and sampled movement to
`input-paths-v1` while live mapping runs.

**Open world** imports a copy of a saved Gameplay world directory, including
compatible `live-world` folders from another platform. **Rebuild recording**
runs the visual tracker over a recorded input path and its adjacent frame
archive. Vision reopens the selected world after restart and extends it when
you resume mapping. **Save copy** exports the evidence and graph to a new
directory. The Gameplay and Hacker maps can be viewed and rebuilt without a
running game.

Both Atlas workspaces have **Atlas states**. Enter a name and choose **Save
state** to keep a snapshot of the active map. **New Atlas** starts an empty
map, and **Load** opens a copy of a selected snapshot for editing. Both
automatically keep the previous nonempty Auto Save as a named restore point.
**Delete** removes the selected state or Auto Save after confirmation.

Gameplay states are stored under `gameplay-atlas-v1/states` and Hacker states
under `hacker-atlas-v1/states`. The existing **Open world** and **Open** actions
also accept external world folders and Hacker ZIPs.

With **Select Profile** and **Gameplay HUD** references ready in **Stencils**,
Vision switches both Atlas autosaves when it recognizes a save slot opening
into Gameplay. Mapping waits for the switch. An existing playthrough reopens
its maps, and a newly created save starts with empty maps and a new notebook.
Reusing a cleared slot keeps the previous playthrough available in **Atlas
states**.

The package includes the .NET runtime. Pass an output directory to `linux/build-linux.sh` when building another package. The smoke test uses Xvfb, Xauth, the X11 development headers, and a C compiler:

```sh
linux/tests/test-capture.sh "$vision"
```

With the native Linux game running in the same desktop session, use `--probe` to confirm Vision has selected it. Use `--capture-once /tmp/hkv-game.bmp` to inspect a normalized frame. A minimized window must be restored before capture. On a Wayland desktop the game must use XWayland for this capture backend.

## Game text

The local reader requires Tesseract 5 and the game's language data. On Debian,
the English packages are `tesseract-ocr` and `tesseract-ocr-eng`. Open
**Live → Game text**, choose the game language, and enable **Read game text**.
**On screen** shows the pixels and numbered line bounds from the latest scan.
**Log** combines repeated readings and saves them in the active playthrough
notebook. With calibrated profile-select and HUD stencils, Vision can select
the notebook when a game loads. Choose the save slot manually when attaching
mid-playthrough or running without those stencils.

The notebook files are in `Notebooks` under the Vision data directory. You can
read a saved slot's Log with the game closed. For a capture audit, run
`hollow-knight-vision-desktop --notebook-trace PATH` and enable the reader.
Each run saves the clean scan images and matching OCR and notebook records.

### Notebook review and quest notes

Start [Ollama for Linux](https://docs.ollama.com/linux) on the loopback
interface and install the model with `ollama pull gemma3:4b`. In **Game text**,
choose the save slot and open **Quest notes**. Use **Load model**, then enable
**Proofread and update notes** to process the saved readings. The notebook
retains the original OCR, and quest notes cite the numbered readings they
were derived from. Use **Save goal** to store a goal with that playthrough.
Proofreading works with game capture off. If the installed Ollama executable
is available and its service is stopped, **Load model** starts it on loopback
for the Vision session.

Open **Live → Thinking** to inspect a decision on a recognized game or menu
frame. **Think now** uses the current frame. **Follow game events** requests
new decisions as Vision recognizes changes. The inspector keeps the exact
frame, request, allowed reply schema, and model reply visible. It validates
the reply against the choices offered for that frame and stores current
decisions under `Thinking`. When Ollama rejects a frame during multimodal
processing, Vision retries the same request on CPU.

To run the decisions in a modded game, open **Controls**, connect the
receiver, choose **Gameplay** or **Hacker**, and open **Thinking**. Enable
**Control modded game** before requesting a decision. **Explore** and
**Traverse** use the domain's selected verified movement checkpoint.
Menu selections require a recognized highlight. **Inspect** and **Listen**
use a current OCR prompt, so enable **Read game text** for those actions.
Vision releases input if the frame, receiver session, or focus changes.
Press **Escape** or use **Stop action** to give control back. Finished
actions save an evaluation under `bot-v1/evaluations`.

### Repeat a bot trial

For a fresh save, choose the playback domain in **Controls** and select
**Fresh trial**. This uses the captured Linux game's Unity save directory,
including its private XDG configuration when set. Confirm **Archive and
start** to let Vision verify the slot 4 backup, clear that slot through the
game, and start playback after the receiver confirms gameplay. Backups live
in `bot-v1/save-archives`. Use **Play bot** when you want to play from the
current save.

Fresh trials use ready examples for **Main Title**, **Select Profile**, and
**Clear Save**, plus the **Gameplay HUD** reference. Open **Stencils** from
**Live** or **Labels** to check which references are available for the game's
language and mode. Select a screen and capture its current image or reopen
its saved reference. Vision guides you through the required boxes in
**Labels**. You can also import the team's existing stencil examples.

Launch the desktop with `--enable-automation-control`, open **Controls**, and
connect the receiver. Run the host from the same Linux user and X11 or
XWayland display as the desktop.

```sh
hollow-knight-vision --bot-demo-control status --enable-automation-control
hollow-knight-vision --bot-demo-control stop --enable-automation-control
```

`status` returns JSON with the current bot state, checkpoint readiness, and
receiver pose when available. After stopping a run, poll `evaluationPending`
and read `evaluationPath` when the archive is ready. Use `mark-return` before a
trial and `return` afterwards to restore and consume that point in the same receiver session
and playthrough. To restore the checkpoint from a recording, use
`restore-start:path-….json` with its filename from `input-paths-v1`.
Checkpoint commands require focused **Controls** and idle modded gameplay.
When running them from a terminal, add a short delay and switch focus to
Vision before the command runs.
During a fresh trial, `phase` tracks menu navigation and `archivePath` points
to the latest verified slot 4 backup.

## Receiver and shared training data

The Linux package can prepare a separate modded copy from a clean, licensed
native Hollow Knight 1.5.12620 installation. Download the official [Modding
API v78 Linux ZIP](https://github.com/hk-modding/api/releases/tag/1.5.12620-78)
and have the .NET 8 SDK available to build the receiver. The source can be
the stock executable, its directory, or an installed GOG folder containing
the `game` directory.

```sh
prepare=(python3 "$package/training/prepare-modded-game.py"
  --source "$stock" --destination "$game" --loader "$loader_zip")
"${prepare[@]}"
"${prepare[@]}" --install
```

The first command checks the game version and loader checksum. The second
publishes the new directory only after installing the loader and building
the receiver. Launch `"$game/hollow_knight.x86_64"` through **Modded** in
Vision, then use `"$vision" --receiver-probe` to verify negotiation. For
custom loader builds, see the [receiver instructions](../macos/hollow-knight-input-receiver/README.md).

Vision data uses `${XDG_DATA_HOME:-$HOME/.local/share}/HollowKnightVision`. Use the shared `training/TrainingPython/hkv_library_transfer.py` tool to import a private training library from another host. Its `--platform windows` option selects ONNX export, which the Linux host also consumes. Current bundles carry the original expert dataset when it is available for a verified bot checkpoint. Older checkpoint-only bundles can be exported again from the machine with the original training run.

In **Bot**, choose **Export for Gym…** to include the authored ground, path
connections, and saved waypoints alongside the checkpoints and expert datasets.
On a sending host with the current checkout, use the shared transfer script's
`--include-gym-inputs` export option:

```sh
python3 macos/TrainingPython/hkv_library_transfer.py export "$support" "$bundle" \
  --include-gym-inputs
```

Import with **Bot → Import library…** or the transfer script's `import`
command. Bundles with waypoints use version 5 and require the updated
transfer tool on both machines. You can still import older Gym bundles. A
geometry-only bundle leaves local waypoints in place. If both libraries have
different edits to the shared Gym inputs, import into a separate `--support`
library. For an ordinary library export, use **Models → Export library**.

For a checkpoint trained with a frozen exit path, **Export for Gym…** also
includes the ground and connections used to encode its expert dataset. The
bundle binds them to that dataset and its exit objective. It uses version 7,
which requires the updated transfer tool on both machines. On the receiving
machine, enter the original **Tutorial exit world X** and **Tutorial exit
world Y** in **Gym training…**, or pass `--exit-path-objective X Y` to the
trainer. **Check inputs** reports which ground and connections it selected.
**Models → Export library** omits the route inputs.

## Concurrent Gymnasium collection on Debian

Run `linux/hnv-training` from the repository root with the matching library,
route and actor handoff described below. Use `linux/hnv-training desktop` to
inspect the separate library. The smoke and train commands load a PPO archive,
which can execute code. Obtain the SHA-256 of the selected actor's `model.zip`
independently from a trusted publisher and set `TRUSTED_MODEL_SHA256` before
running either command.

```sh
game="$HOME/Games/Hollow Knight Modded"
linux/hnv-training check --steam-game "$game"
linux/hnv-training smoke --trusted-model-sha256 "$TRUSTED_MODEL_SHA256"
linux/hnv-training collect --steam-game "$game" --workers 2 --steps 32
linux/hnv-training train --trusted-model-sha256 "$TRUSTED_MODEL_SHA256" --steam-game "$game" --workers 2 --steps 32
```

To coordinate several machines, use `collect` with `--spawn-at` and
`--observe-at` set to absolute times with a UTC offset, such as
`2030-01-01T12:00:00Z`. Set the launch time separately for each host to
allow for loading. Give all hosts the same first-decision target. Use
`--interval 1` to space batches one second apart without changing the six
physics ticks per action. The first ready game waits at most 18 seconds for
the target to avoid the receiver's 30-second idle timeout. A slow reset
can delay the first decision. Compare actual `firstStepAt` and `lastStepAt`
values in the receipts, in Unix seconds, to measure overlap.

- `check` verifies the checkpoint, native actor, projection and route. Omit
  the game option to check just the handoff. `smoke` exercises a disposable
  PPO update on synthetic observations. Neither starts a game.
- `collect` starts one or two headless games on the King's Pass entrance route
  and records independent Gymnasium trajectories. `train` collects **fresh**
  trajectories and runs one CPU PPO update. Each invocation starts from the
  frozen wide model. Use `--actor control` for the paired control.
- Both live commands require an explicit game. For a standalone installation
  prepared by `prepare-modded-game.py`, use `--standalone-game "$game"`.
  No fallback installation is selected. Steam-backed sessions on different
  machines can interfere with one another. Check the other hosts first.
- Each worker has its own Unity launch directory, log, no-save episode, seeds,
  encoder and configuration. Workers share the installed game data. A batch
  requires continuous play and six ticks per decision. Collection accepts
  1–128 decisions per worker. Training requires a multiple of 32. An early
  episode end or loss of control aborts the batch. The action check compares
  the nine reflected or unreflected controls with Gym's `info["applied"]`.
- Find each completed run under `~/.local/share/HNV-Training/runs/`. Its
  `receipt.json` identifies the input files, game and encoder processes,
  episode IDs, overlap, and hashes of the worker NPZ files. A training run
  also saves a `candidate/` checkpoint and verifies exact policy and optimizer
  reload plus native inference. No command promotes weights or admits samples
  to a remote campaign. A folder without a receipt is incomplete.

For development, run `linux/hnv-training` directly. Set `HKV_VISION` to a
published host executable and `HNV_TRAINING_ROOT` to a private workspace
containing `library/` (the imported bundle and matching ground and connections),
`sidecar/` (the verified handoff), and an empty `runs/` directory. Keep the
handoff and runs outside Git. The handoff uses `sidecar/contracts/linux-handoff.json`,
`sidecar/contracts/projection.json`, and `sidecar/route/campaign-courses.json`.

## Training

Run `linux/setup-training.sh` from a checkout or `training/setup-training.sh`
from an installed package with [uv](https://docs.astral.sh/uv/getting-started/installation/)
available. The default runtime location is `training-v1/runtime/linux` under
the Vision data directory. The detector uses CPU PyTorch and produces ONNX.
Libraries opened with `--support` share these installed runtimes. Set
`HKV_TRAINING_ENV` to use a different runtime directory with the installer,
desktop, and readiness audit. The audit also accepts `--runtime` as a
command-line override.

Bot setup tries the CUDA 12.6 build when the NVIDIA driver exposes a CUDA
device. It checks dependencies and runs a matrix multiplication before
selecting the new environment. Automatic setup falls back to CPU if CUDA
cannot be qualified. Set `HKV_TORCH_BACKEND=cpu` to select CPU or specify a
compatible build such as `cu126`. A failed explicit selection leaves the
current bot environment selected. Use `--bot-python` to resolve the selected
interpreter. The trainer still benchmarks the individual workload before
using an accelerator in `--device auto` mode.

```sh
support="${XDG_DATA_HOME:-$HOME/.local/share}/HollowKnightVision"
runtime="$support/training-v1/runtime/linux"
package="$(dirname "$vision")"
bot_python="$("$package/training/setup-training.sh" --bot-python)"

"$runtime/detector/bin/python" "$package/training/TrainingPython/hkv_incremental_trainer.py" \
  --dataset "$dataset" --output "$run" --device cpu --export-format onnx

"$bot_python" "$package/training/BotPython/train_hacker_gym.py" \
  --game "$game/hollow_knight.x86_64" --vision "$vision" --support "$support" \
  --domain hacker --check-ready

"$bot_python" "$package/training/BotPython/train_hacker_gym.py" \
  --game "$game/hollow_knight.x86_64" --vision "$vision" --support "$support" \
  --domain hacker --rounds 1
```

Use `--check-ready` with either domain to verify the selected checkpoint, expert dataset, authored ground, and runtime before launching the game. Live Gym needs an installed receiver and a verified bot checkpoint for the domain being trained. Gameplay Gym also needs an ONNX detector and usable HUD evidence. Keep the coordinated training inputs fixed while comparing policies so the host can validate their identity.

In the Linux desktop, choose the domain in **Bot**, then open **Gym training…**.
**Check library** verifies the selected checkpoint, expert dataset, and
authored route without a game installation.
**Check inputs** validates the selected checkpoint, dataset, authored ground,
and modded installation with Hollow Knight closed. **Probe game worker**
exercises movement and observations in a private no-save session. Use
**Start PPO** to run a bounded training session with the chosen checkpoint,
then **Stop** to let the trainer release its worker. Desktop PPO logs are
saved under `bot-v1/gym/desktop-jobs` in the selected support library.

In Hacker Gym, switch **Workflow** to **Waypoint practice** to exercise saved
King’s Pass waypoints with the Traverse policy. **One waypoint order** runs
the saved pin numbers you enter, in that order. The full benchmarks use pins
1–4 and run 24 orders or 120 directed pair trials. Import the library with
the authored floors, path connections, and pins before running a benchmark.
**Check library** validates the selected waypoint or crossing plan without an
installed game. It checks the saved pins or crossing floors and the Traverse
policy, and verifies a supplied stage 0 gate before a stage 1 plan. **Check
inputs** also checks the selected game path without opening Hollow Knight.
From the command line, run `waypoint_practice.py` with the chosen mode and
`--check-library`; the library check can run without `--game` or `--output`.
The native waypoint runner accepts full-width and compact Traverse exports.
The crossing gate and crossing training use the two authored crossing
courses. Crossing training needs a schema-17 frontier-relative PPO
checkpoint, and stage 1 requires a passing stage 0 gate for the same
weights. Each run keeps its report or candidate and log under
`bot-v1/gym/waypoint-runs` in the selected library. A benchmark saves its report
after every completed trial. To continue a stopped benchmark, choose the same
experiment and settings and select the previous JSON file under **Resume report**.
On the command line, rerun the same benchmark with `--resume --output REPORT.json`.
Completed trials, including failed attempts, are kept. If a trial was in progress
when the run stopped, its seed starts again. Resuming requires a report with the
same ordered trial plan, actor export, authored inputs, and game and trainer
runtime. **Check library** can verify the plan and count remaining trials
offline. **Check inputs** also checks the saved runtime. Reports generated before
resume support remain readable as results, including as stage 0 gate evidence.

Run the Linux readiness audit from the package to check both domains together:

```sh
"$package/hollow-knight-vision-readiness" --offline-only --support "$support"
"$package/hollow-knight-vision-readiness" --library-only --support "$support"
"$package/hollow-knight-vision-readiness" --support "$support" \
  --game "$game/hollow_knight.x86_64" --standalone
```

The first command checks the published host and desktop, trainer Python
environments, and native ONNX inference. It reports the bot interpreter and
the device that passed a compute check. **Library-only** also verifies the
Gym checkpoints, datasets, and authored inputs for both observation domains.
For one domain, pass `--check-library --domain gameplay` or
`--check-library --domain hacker` to the Gym trainer. Add
`--exit-path-objective X Y` when checking a specific frozen exit route.
The third command also reports the mod
installation, authored Atlas inputs, runtime identities, and both Gym
checkpoints and expert datasets. Optional `--loader-reference` and
`--receiver-reference` paths compare the installed files to local builds.
Each command prints JSON and returns a nonzero exit status if a check fails.
The default audit checks the files without starting a game. Add `--live` to
exercise Gameplay and Hacker in private no-save episodes. Each worker checks
that it can see the opening room, apply rightward movement, and measure the
result. The live report includes the observed ticks and distance. The probe
uses the selected checkpoint's observation format in a disposable episode.

```sh
"$package/hollow-knight-vision-readiness" --support "$support" \
  --game "$game/hollow_knight.x86_64" --standalone --live --mesa-software
```

Use `--check-worker` on `train_hacker_gym.py` to exercise one domain with the
same checks. For a Steam edition, omit `--standalone`. The software rendering
option applies to Gameplay on Linux.

## Training without Steam

Detector training and behavior cloning use saved data and do not launch the
game. In the **Bot** workspace, import a shared training library with
completed demonstrations, select **Gameplay** or **Hacker**, and choose
**Train**. **Train both** runs the eligible domains in sequence. Vision
snapshots the demonstrations, holds out clips for validation, and verifies
that the native policy agrees with the trainer before selecting the
checkpoint. The same workspace shows validation scores and lets you switch
to another verified checkpoint or restore the previous one. Runs retain
their training logs under `bot-v1/training-runs`.

In **Bot → Compare checkpoints…**, score one verified checkpoint or compare
two from the same domain and expert dataset. Vision finds the exact original
dataset in the local or imported training library. Use **Choose dataset…**
to supply a copy from another location. The window shows agreement and loss
on held-out states under both action histories. Use **Save report…** to save
the full score breakdown and confusion matrices.

The same offline evaluator also accepts an explicit dataset on the command line.

```sh
"$bot_python" -B "$package/training/BotPython/evaluate_bot_checkpoints.py" \
  --dataset "$dataset" "$baseline_checkpoint" "$candidate_checkpoint" > comparison.json
```

The JSON report identifies the dataset, policy exports, and shared validation
sessions. It reports action agreement, loss, and per-control confusion matrices
with both the recorded control history and each policy's own control history.
Both scores use recorded game states. The evaluator skips sessions listed in
any selected checkpoint's training or ancestor history and leaves the library
and active checkpoint selection untouched.

If a bundle carries a verified checkpoint and its original expert dataset,
select that checkpoint in **Bot** and choose **Continue from dataset**.
This trains for 20 epochs using the archived data and the checkpoint's
original whole-session validation split. It also reuses any Gym rehearsal
observations carried in the checkpoint. Vision verifies native inference and
saves the candidate and `comparison.json` in a separate library under
`bot-v1/offline-experiments`. Use **Show offline experiment…** to open its
folder. The comparison reuses the original holdout and measures imitation
on recorded states.

The continuation restores the actor and value tensors and starts a fresh
optimizer. It reads the policy state dictionary from the checkpoint archive.
[Stable Baselines3 save format](https://stable-baselines3.readthedocs.io/en/master/guide/save_format.html) · [PyTorch tensor loading](https://docs.pytorch.org/docs/stable/notes/serialization.html#torch-load-with-weights-only-true)

```sh
"$bot_python" -B "$package/training/BotPython/continue_bot_archive.py" \
  --support "$support" --checkpoint "$checkpoint" --output "$experiment" \
  --vision "$vision" --epochs 20
```

Use `--dataset` for a separate copy of the exact `dataset.npz`. To inspect
or export the candidate as a training bundle, open Vision with
`--support "$experiment"` and choose its observation domain. The experiment
has its own playback selection and includes the dataset needed for comparison
on another machine.
When the source dataset has a verified frozen exit path, the experiment also
keeps its original ground, connections, and objective receipt. The isolated
library starts with that geometry, so you can use **Export for Gym…** to
share the continued checkpoint and its route together.

To verify a shared full-width and compact PPO comparison on Linux with the
game closed, copy its comparison folder and run:

```sh
"$bot_python" -B "$package/training/BotPython/compare_policy_inputs.py" \
  --output "$comparison" --stage verify > native-parity.json
```

Vision checks both saved branches against their checkpoint tensors and runs
the native player on the saved parity fixtures. The report identifies the
comparison, branch files, and local Vision host by fingerprint. It records
native inference parity for those fixtures. For a separate check of the
learner, champion, and authored inputs, also pass `--run "$ppo_run"`.
Live paired comparisons use the exit objective saved in the source PPO run.
If an older comparison omits the source run's exit objective, train both
branches for that objective before evaluating the comparison.

To run behavior cloning from the command line, export completed
demonstrations from one domain with `training/BotPython/hkv_bot_dataset.py
export`, then pass the exported dataset to
`training/BotPython/train_behavior_cloning.py`. Hold out separate recording
sessions for validation.

For live Gym rollouts, install a licensed standalone Linux copy of Hollow
Knight 1.5.12620, such as the
[GOG offline installer](https://www.gog.com/en/game/hollow_knight). Prepare
its modded copy with the installer above. Supply its native executable with `--game`
and add `--standalone` to the Gym trainer, policy comparison, or waypoint
practice command. The worker launches the selected executable directly, omits
Steam launch variables, and gives Unity a private configuration directory for
each Linux episode. It seeds the game's language preferences from the Vision
library's selected language, defaulting to English, so a fresh worker can
reach mod loading without waiting for the first-run language menu. Vision
checks its install receipt when a modded copy came from a Steam library.
Standalone Gym runs use their own experiment identity.

If a local Mesa hardware driver produces corrupted Gameplay Gym images, add
`--mesa-software` to the trainer and policy comparison commands. It selects
software rendering for the Unity worker. The renderer is part of the saved
experiment identity.

Gameplay Gym uses the library's active detector and falls back to the Linux
package's bundled detector when the library has none. On Linux, a weak Knight
detection can enter the policy observation when the same frame also shows a
matching mask and eye. The detector score stays available in the observation
for review. For a dedicated Knight
model, pass `--knight-localizer PATH` with an ONNX run directory or
run-bound actor calibration receipt. Use the same detector inputs for
training and comparison.

The support library can also contain a `hud-stencil-v1.json` calibration.
With a configured minimum row size, Vision requires a contiguous row of
that size before reporting health. Visibly empty masks count toward row
coverage. The calibration is included in the Gym input fingerprint and
training-library transfers.
