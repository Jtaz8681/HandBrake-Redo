# Library Monitor (Ethos Media Manager, Windows)

> Ethos Media Manager is based on [HandBrake](https://handbrake.fr) — GPL v2; the engine, presets and interface are HandBrake's, under their licence.

The Library Monitor watches folder trees and converts every media file in them to a preset, one file at a time, with a safety net around every replacement: the original is **never deleted** while it is the only good copy. It lives inside Ethos Media Manager: **Tools → Library Monitor**, or the *Library Monitor* toolbar button next to the Activity Log.

It is **off by default**. Nothing happens until you add a library and switch *Monitoring enabled* on.

---

## What it does, in one paragraph

Each library is scanned on its own interval (default every 15 minutes). A file is considered when it is stable (unchanged across two scans and older than the stability window), large enough, not excluded, and not already processed. The file is probed (duration, codecs, tracks); if it already matches the target format it is *Skipped*, otherwise it is encoded to a **temporary file in the same folder** (`Movie.mkv.hbpart` — not a media extension, so Plex and Sonarr ignore it). When the encode finishes the output is scanned again and compared with the source; only if that passes is the file swapped in: **the original is moved to the backup folder first**, then the temporary file is renamed into place. The backup is deleted after the retention period (default 30 days) — and only while the converted file is still in place.

The monitor's encodes appear in Ethos Media Manager's **Queue** tab like any other job, so you can see them, pause them and read their logs.

---

## Quick start

1. **Tools → Library Monitor**.
2. Set the **default backup folder** (for example `E:\Backups\EthosMediaManager`) and a **limit in GB** if the backup drive is small (0 = unlimited). With a limit set, the usage text shows how much the backups currently hold.
3. **Add library**:
   - **Watched folder**: the folder to watch. **Subfolder depth**: *Unlimited*, or a number (0 = root folder only).
   - **Preset**: what every file is converted to (for example *Fast 1080p30* or an NVENC preset).
   - **Backup folder**: pre-filled with the default. It must not be inside the watched folder, and the watched folder must not be inside it.
   - Optionally switch **Dry run** on for the first scan if you want to see what *would* happen: with dry run on the monitor only lists decisions ("Dry run: would convert …"), it never writes to the library. It is off by default.
4. Select the library, click **Scan now**, then **Files / jobs** to see every file and its state.
5. Switch *Dry run* off when the list looks right. Conversions start at the next scan (or immediately with *Scan now*).

**Start with Windows** registers Ethos Media Manager in the Windows Run key (value `EthosMediaManager`) with `--start-minimized`; monitoring resumes at login. Combine it with Ethos Media Manager's existing *minimise to tray* option if you want it out of the way.

---

## The library settings

| Setting | Meaning |
|---|---|
| Watched folder, depth | What is watched. Depth counts folder levels below the watched folder. |
| Enabled | A library can be paused individually. |
| Preset | The preset used for every conversion (resolved live: a deleted preset stops the library's jobs in *Needs review*). |
| Video extensions | Extensions (without the dot) treated as media. Default: mkv, mp4, avi, m4v, mov, wmv, flv, webm, mpg, mpeg, ts, m2ts, vob. |
| Exclude patterns | Glob patterns, separated by `;`. A pattern matches the file name, the path relative to the watched folder, or the name of any parent folder up to the watched folder, so `Extras` skips everything inside any folder called *Extras*. |
| Skip files smaller than (MB) | Samples and leftovers are ignored (default 50 MB). |
| Wait for files to settle (minutes) | A file must be unchanged across two scans **and** at least this old (default 10 min). Raise it for slow copies. |
| Skip already compliant files | A file whose container/video codec already matches the preset is not converted. |
| Compliant audio codecs | When set, a file is only "compliant" if every audio track is in this list (short names such as `aac, eac3`). Blank: audio is not considered. |
| Duration tolerance | The output's duration may differ by the larger of these two values (default 2 s / 1 %). A larger difference fails verification. |
| Backup folder | Where originals are moved when the converted file is swapped in. The library's folder structure is mirrored; an existing backup is never overwritten (a timestamp is appended instead). |
| Keep backups for (days) | Retention period (default 30). |
| Delete expired backups automatically | Runs the retention pass once a day. Off: backups stay until you use *Clean expired backups* or *Delete all backups*. |
| Scan every (minutes) / Scan when Ethos Media Manager starts | Schedule (default 15 min, scan at start). |
| Encode queue slots | How many of this library's files may wait in the encode queue at once (default 1). |
| Minimum free space (GB) | No encode starts while the output drive has less free space than this, or less than 1.2 × the source size. |

---

## What happens to a file — the states

| State | Meaning | What you can do |
|---|---|---|
| **Discovered** | Seen by the scanner, decision made, waiting to be handed to the encode queue. | — |
| **Queued** | In the encode queue or encoding. It is a normal Queue entry. | Pause it in the Queue tab (it resumes with the queue). Removing the entry returns the job to the pool and counts as an attempt (three removals end in *Needs review*). |
| **Verifying** | Encode finished; the output is being scanned and compared with the source. | — |
| **Replacing** | The original is being moved to the backup folder and the output renamed into place. Journaled before anything moves. | — |
| **Completed** | The converted file is in place; the original is in the backup folder until retention removes it. | Show history, Open backup |
| **Skipped** | Not processed by design: already compliant, dry run, the file changed since it was discovered, or you discarded an output. | — |
| **Failed** | Processing failed (encode error, the file changed during the encode, a locked file). **Nothing in your library was changed.** | Retry, Discard output (only when an output was kept), Show history |
| **Needs review** | A human must decide: verification found a difference, the file could not be probed or scanned, or the output could not be verified. | Retry, Replace anyway, Discard output |
| **Waiting for backup space** | Verified, but moving the original to the backup folder would exceed your backup limit. Held until space is freed. | Discard output |

### Recovering from *Needs attention* (Failed / Needs review)

1. Open **Files / jobs** with the filter *Needs attention*; select the file and click **Show history**. The message says exactly what failed (for example "Verification failed: audio tracks: expected 2, found 1").
2. Choose:
   - **Retry** — decide the file again from scratch (the original is untouched; the output is deleted).
   - **Replace anyway** — *Needs review only*, when a verified output exists: put the kept output in place despite the warning. The original still goes to the backup folder, so nothing is lost.
   - **Discard output** — delete the temporary output and close the job. The original is untouched.
3. **Open file location** / **Open backup** show the files in Explorer.

An output that was kept (a job in *Needs review*, or a replace that failed and left the output in place) stays on disk (as `*.hbpart`) until you Retry or Discard it, so you can inspect it. A failed encode's partial output is deleted; *Show history* says what went wrong.

---

## The safety model

Every rule below is enforced by the engine, not by the user interface.

1. **Nothing is replaced before the output is verified.** The output is scanned again and compared with the source: duration (within the tolerance), video codec family, audio and subtitle track counts, resolution (when the preset does not crop or scale). A failed check leaves the original untouched and the output in place for you to inspect.
2. **Identity is checked again before the replace.** The source's size, last-write time **and** a SHA-256 fingerprint of its first and last 64 KB must match what was recorded when the job was created. If Sonarr/Radarr upgraded or touched the file in the meantime, the job aborts and the **new** file is never touched. The verified output's fingerprint is checked too, so a rewritten temporary file is never installed.
3. **The temporary output lives in the source's own folder** (`Movie.mkv.hbpart`), so the final step is an atomic rename on the same volume. `.hbpart` is not a media extension, so Plex and Sonarr ignore it.
4. **The original goes to the backup folder first.** Same volume: an atomic rename. Different volume: copy, verify the size, then delete. Only then is the output renamed into place; if that final rename fails (Plex holding the file — five retries over about ten seconds), the original is moved back and the job ends *Failed*. You can retry later.
5. **Every state change is written to the journal before its side effect.** If Ethos Media Manager is killed at any point, the next start recovers: a finished swap is recognised, an interrupted one is rolled back (the original is put back from the backup folder), and an interrupted encode is re-queued — a close during an encode does not count as a failed attempt.
6. **Dry run never writes** to the library. It only lists decisions.
7. **Backups are never overwritten.** If the mirrored path is taken, a timestamp is appended.
8. **Retention deletes a backup only when** the job is *Completed*, its verification passed, the backup's size **and** last-write time equal the recorded original, and it is older than the retention period.
9. **Never delete the last remaining copy.** Before deleting a backup the retention checks that the converted output is still in place with the recorded size. If you removed or renamed the output, its backup is kept forever. *Delete all backups* applies the same guards.
10. **The monitor never converts its own output.** A file that matches a completed job's output is treated as processed.
11. **Backup space is a hard budget.** When the backup folder is at your limit, no new encode starts and no replace happens; the monitor window shows a red *PAUSED* banner and a notification is sent once. Conversions resume by themselves after you free space (delete backups in Explorer, *Clean expired backups* or *Delete all backups*).
12. **One file is never encoded twice at once.** A file that is already in your encode queue, or handled by another library, is left alone and re-evaluated later.
13. **Your own work comes first.** Probes share Ethos Media Manager's scanner, so files are only probed while the encode queue is idle, and a probe is preempted by your own scan (the file simply waits for the next scan; after three failed attempts in a row it goes to *Needs review*). The monitor only starts the queue when it was empty and idle — never over your pause or ahead of your jobs. The *When done* action (sleep / shutdown) is skipped while monitoring is enabled.

**What verification is not.** It compares the scanned facts of source and output; it does not decode every frame of the output. The backup period is the safety net for whatever verification misses — keep it long enough to notice a problem.

---

## Where things live

- **Backups**: the library's backup folder, mirroring the watched folder's structure (`E:\Backups\EthosMediaManager\Movies\Action\Movie.mkv`).
- **Settings and journals**: `%APPDATA%\EthosMediaManager\library-monitor\` (nightly builds: `%APPDATA%\EthosMediaManager\Nightly\library-monitor\`) (`libraries.json`, one `*.journal.json` per library, one `*.scan.json` stability snapshot per library). Removing a library from the monitor keeps its journal and its backups on disk.
- **Temporary outputs**: next to the source file (`*.hbpart`).

The journal is plain JSON and is saved before every side effect. A journal that cannot be read (permissions, a sharing violation) makes that library skip the session. A journal with corrupt content is set aside as `.corrupt-*` and the library starts with an empty journal, so its files are evaluated again from scratch.

---

## Sonarr, Radarr, qBittorrent

- **Copy / hardlink import (the usual setup): safe.** The file in your library is a separate copy (or a hardlink) of the torrent's data; replacing the library file does not touch the torrent's data, so seeding continues. The original library file ends up in the backup folder.
- **Move import: not safe for seeding.** With *Move*, the library file *is* the torrent's data. After the monitor replaces it, the torrent client still points at the converted file (and fails its hash check); the original sits in the backup folder. Either switch Sonarr/Radarr to copy/hardlink, or exclude those folders.
- **qBittorrent**: never point a library at a torrent's download folder — use a copy/hardlink import into the watched folder, or an exclude pattern. A check against the qBittorrent API is planned but not implemented.
- **Plex** holding a file during the final rename: five retries over about ten seconds, then the original is put back and the job ends *Failed*. Retry it later, or pause Plex during the swap.

---

## Good to know

- The first scan of a large library is slow: at most 200 files are probed per cycle, and only while the queue is idle. Later scans are fast (unchanged files are recognised by size and last-write time and not probed again).
- Brand-new files wait for one full interval plus the stability window before they are considered, so a copy in progress is never encoded.
- Files are not renamed: the monitor keeps the original file name and only swaps the extension when the preset's container differs (`Movie.avi` → `Movie.mkv`).
- Unknown source codec names are never treated as compliant; exotic codecs can be excluded by pattern.
- Dry run lists every file it would convert. Switch dry run off and those files are probed and converted at the next scan.
- Changing a library's preset never re-converts files that are already the recorded output of a *Completed* job — that rule is what prevents re-encode loops. To convert such files again, add a new library (a fresh journal) — and switch **Skip already compliant files** off if the files already match the preset.
- Freeing backup space or raising the limit does not resume conversions instantly: the paused jobs continue at the library's next scan, not immediately. *Scan now* starts one at once.
- *Delete all backups* removes only the backups recorded in the **selected library's** journal. Backups left behind by a library you removed still count toward the limit but must be deleted in Explorer (as the *PAUSED* banner says); the command's report tells you when that is the case.
- The journal files of removed libraries are intentionally kept under `library-monitor\` so their history survives; delete them by hand if you no longer need them.
