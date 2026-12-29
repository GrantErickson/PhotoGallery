# Sharing the library between computers through OneDrive

Status: plan, being built on branch `cloud`. It replaces the Azure plan of 2026-12-28 (commit `3844408`): no server,
no monthly cost. Figures marked *measured* come from a scratch copy of the real library (2026-12-28/29); *estimate*
means still to be measured.

## Goal

- Nothing is lost if a computer dies, and no one computer has to be on.
- The main PC, the kitchen PC and the laptop all work with the same library, at home or away.
- AI bots can search the library quickly.
- Photos and videos stay where they are, in OneDrive.

Decided:

- **Windows only for now.** An iPad app, browsers away from home and bots in the cloud come later, if at all (see
  [Later](#later-ipad-browsers-away-from-home-bots-in-the-cloud)).
- **No server.** The computers keep each other up to date through a folder in OneDrive.
- **Indexing only on a computer that has downloaded the entire Pictures folder.**
- **No data files in the photo folders.** Everything the app shares lives in its own folder.

## Shape

```
                  OneDrive (your account)
   ┌──────────────────────────────────────────────────────────────┐
   │  Pictures\ …             the photos and videos, as today      │
   │  Apps\Photo Gallery\     the shared library                   │
   │     computers\<each>\    change files, one writer each         │
   │     copies\              full copies, weekly or on request     │
   │     thumbs\              thumbnail and face-picture packs      │
   └────────▲───────────────────────▲───────────────────────▲──────┘
            │                       │                       │
        Main PC                 Kitchen PC               Laptop
        all photos on disk      photos when opened       photos when opened
        indexes; writes         its own database,        its own database,
        copies and thumbnails   thumbnails kept          thumbnails kept
```

Each computer keeps its own database, as today, so browsing, filters and search stay as fast as now and work offline.
Only changes travel. The database file itself never goes into OneDrive: SQLite files get corrupted when they're synced
while open, and two computers' versions of one file can't be merged.

## The library folder

`OneDrive\Apps\Photo Gallery` by default, chosen when sharing starts. It must be outside the photo folders and not
shared with anyone: it holds names, face positions, ratings, captions, the text found in photos and what's said in
videos.

```
Apps\Photo Gallery\
  README.md                      what's here and how to read it, for people and AI
  computers\
    Kitchen-3f2a\                written only by that computer
      computer.json              its name, when it last wrote, how far it has read each other computer
      changes\
        000000042.jsonl          its changes, one per line; never edited once written
  copies\
    2026-12-27.json              a full copy: its pieces, and the last change file of each computer it includes
    Media-<hash>.jsonl.gz        pieces of the copies, named by their content, shared between copies
  thumbs\
    000117.pack                  about 1,000 thumbnails each, written only by the indexing computer
```

The rule that keeps OneDrive out of trouble: **every file has one writer, and no file is edited after it's written.**
OneDrive only makes conflict copies when two computers change the same file, so it never has to here, whatever the
file sizes. The merging happens in the app, from what the files say.

- A computer writes a change file a few seconds after a burst of changes stops: one file per burst, not per change.
  It writes under a name readers ignore, then renames it. The last line gives the number of changes, so a
  half-downloaded file is left for later.
- Change files over 1 MB (a big indexing run) are gzip-compressed; the rest stay plain text.
- Each computer deletes its own change files once a full copy includes them and they're more than 35 days old. With
  the copies and change files kept for a month, the files are a restore point for any moment in that month.
- The indexing computer deletes pieces no kept copy lists any more.
- A few hundred to a couple of thousand files in all. Microsoft has suggested no more than 300,000 items for the
  OneDrive sync app, and the photos and videos already come to about 260,000, so one file per change was ruled out.

## What's in the files

JSON lines with the database's own table and column names, times as readable UTC, and paths in their shared form
(`{OneDrive}\…`). A change file:

```
{"file":42,"computer":"Kitchen-3f2a","format":1,"written":"2026-12-29T10:14:05.120Z"}
{"table":"Media","key":[123456],"at":"2026-12-29T10:14:03.512Z","set":{"Rating":5},"rest":{"Path":"{OneDrive}\\Pictures\\2019\\Germany\\IMG_2041.jpg", …}}
{"table":"AlbumMedia","key":[903512345678901,123456],"at":"2026-12-29T10:14:04.007Z","new":{"SortOrder":12}}
{"table":"MediaTags","key":[123456,2718281828459045],"at":"2026-12-29T10:14:04.900Z","deleted":true}
{"end":3}
```

- `set`: the fields that changed, at the line's time. `rest`: the row's other fields, so a computer that doesn't have
  the row yet can make it. `new`: a new row. `deleted`: a row removed.
- A full copy's pieces hold one row per line, each with when it last changed (and, for a field changed separately,
  when that field did).
- `README.md` in the folder explains all this, so any AI with a code tool, or a person, can load the data without the
  app, and the data isn't locked in if the app ever stops working.

## How the computers stay in step

Most of this is the sync engine already built in `PhotoGallery.Core/Sync` (phase 1); what changes is noted.

- **Noting changes**: triggers on each shared table note which row changed, which fields and when. Nothing in the code
  that writes has to change. *Built.*
- **Writing**: the noted changes become the computer's next change file, with the rows' current values. *New: a file
  instead of a call to a server.*
- **Reading**: the computer reads every other computer's change files it hasn't read yet (OneDrive tells it through
  the folder changing, and it checks every minute anyway), and merges them into its database.
- **Merging, per field, latest wins**: if the laptop rates a photo while the indexing computer updates its location,
  both survive. If two computers change the same field, the later change wins; same time, the computer name decides.
  Every computer ends up the same whatever order the files arrive in, and reading a file twice does no harm. *Built
  (the rules); new: each computer merges for itself, so it keeps, for each row, when it was made, changed and removed,
  and when fields changed separately.*
- **Deletes**: a removal wins over older changes; a later change to a removed row doesn't bring it back; only adding it
  again does. *Built.*
- **A change not yet written is never overwritten** by an older one arriving. *Built.*
- **Clocks**: each change carries its computer's time, but never earlier than the newest change that computer has
  read, so a computer whose clock is a little behind can't lose its own changes. Windows keeps clocks right by itself.
  *New.*
- **Ids can't clash**: rows made on any computer (albums, tags, places, name changes) get ids made from the time and
  random bits; a tag gets the same id on every computer for the same name, so two computers making "Christmas" make
  one tag. *Built.* Photos and folders get the same kind of ids, so ids are never reused and two computers indexing
  for a few minutes at once can't clash. *New.*
- **Two rows for the same thing** (the same photo indexed by two computers during a hand-over): the row made first is
  kept on every computer, the other removed. *New: today the hub's row wins.*
- **Paths** are translated between each computer's OneDrive folder and the shared form. *Built.*
- **What's derived stays local**: each computer updates its own full-text index and in-memory search data from the
  changes it reads. *Built.*
- **Not shared**: each computer's own settings, sign-ins, OneDrive sync position, and caches.
- On each computer only the copy of the app that holds the background-work lock reads and writes the library folder.

## Full copies

- Written by the indexing computer weekly, or when asked in Settings. The first one is written when sharing starts.
- Split into pieces: the photo tables (photos, search data, text in photos, faces, tags, places, transcripts) by
  ranges of about 10,000 photos, the rest a piece each. A new copy rewrites only the pieces whose rows changed, and
  pieces are named by their content, so kept copies share the ones that didn't.
- Each copy lists the last change file of each computer it includes, so a computer starting from it knows which change
  files to read next.
- The last 4 copies are kept. Other computers don't keep copies on disk; they download one only to join or rebuild.

**A computer joining**: download the latest copy's pieces, load them into a new database, read the change files
written since, done. Thumbnail packs download in the background, and tiles appear as they arrive. A computer whose
database is damaged, or that was away so long its next change files are gone, rebuilds the same way, keeping any
changes it hadn't written yet.

## Thumbnails and face pictures

Other computers can't make thumbnails without downloading every photo, so the indexing computer shares them.

- Packs of about 1,000 thumbnails (about 23 MB each, about 260 packs for 6 GB), not 260,000 single files.
- Packs are never edited. A thumbnail made again (an edit, a rotation, a new version of the file) goes into a new
  pack; packs mostly made of replaced thumbnails are rewritten during a full copy.
- Which pack holds each photo's thumbnail is a shared table, so it travels with the other changes.
- Each computer keeps the packs and copies thumbnails into its own cache as it shows them. A laptop short of space
  can leave the packs online-only and download one the first time it shows a photo from it.
- Face pictures (14 MB today) go the same way.
- Motion clips of live photos stay per computer, fetched when played, as today.

## On each computer

- **Kept on disk**: its database (1.1 GB today), the change files, the thumbnail packs (6 GB), and the text half of
  the search model (237 MB). The app marks the library folder "Always keep on this device" (`attrib +p`) and warns
  if it stops being so.
- **Photos and videos**: online-only unless the computer is the indexing one. One downloads when you open, edit,
  email or copy it; OneDrive's Files On-Demand does this when the app reads the file. Windows may later free up photos
  you haven't opened in a while.
- **Nothing reads photos in bulk** on a computer that isn't indexing, or it would download the whole library. The app
  already skips online-only files when making thumbnails or finding duplicates; the background jobs below are off.
- **Anything that changes a file** (rotating, saving an edit as a copy, deleting) works as today on any computer.
  OneDrive carries the file, and the indexing computer picks up the result.

## The indexing computer

One computer at a time does the work that needs the files, the GPU or the OneDrive web session:

- finds new, changed and removed photos and indexes them (dates, places, search data, text in photos, faces);
- transcribes videos; looks up places from OpenStreetMap; compresses videos;
- reads people and tags from OneDrive, and sends name changes made on any computer back to it;
- publishes albums, tags, captions and favorites to OneDrive;
- makes thumbnails and face pictures for everyone, and writes the full copies.

Its results reach the others like any change: about 3 KB a photo before compression.

- **Who may index**: only a computer where every library folder is set to "Always keep on this device" and no file in
  it is online-only. The app checks when indexing is turned on and before each run. Files that become online-only
  later are skipped, as today, and shown as a warning until they're downloaded again.
- **One at a time**: which computer indexes is part of the shared library. Turning it on on one computer turns it off
  on the one that had it, once that one reads the change. A few minutes of both at once does no harm (ids can't
  clash; a photo indexed twice keeps one row).
- **If the main PC dies**: another computer joins (it already has), downloads the whole Pictures folder, and takes the
  job over. Nothing is lost; only new photos wait meanwhile.

## Bots

- **The main way**: MCP tools on the app's Remote access server, on any computer running the app (each has the whole
  library): `search_photos`, `get_photo`, `find_similar`, `list_names`. They give current data and the app's
  understanding of people, places, dates and what's in a picture, in milliseconds. Home network only, a key for each
  bot; bots on the computer itself use `localhost`.
- **The fallback**: the library folder's plain format and README let an AI with a code tool read the data directly.
  It would have to merge the change files itself and can't rank by what's in a picture (the search data means
  something only to the image model), so it's for when the app isn't available.

## Costs and timings

| | |
|---|---|
| Money | nothing beyond OneDrive space: about 7 GB (copies about 0.3–1 GB, thumbnails 6 GB, change files) |
| Disk on each other computer | database 1.1 GB, thumbnails 6 GB, search text model 237 MB; photos only as opened |
| A full copy | 1.95 million rows, 818 MB raw, **281 MB** gzip-compressed (*measured*); written in 21 s on this PC (*measured*) |
| Sharing starts, from the main PC | the first copy: about 2 minutes at the 20 Mbps upload; thumbnails: about 40 minutes |
| A computer joins | downloads 281 MB, then loads about 17,000 rows a second (*measured*): about 2 minutes; thumbnails in the background |
| Noting changes | about 0.1 ms more per write statement, 2.4 µs per row in a statement that writes many (*measured*) |
| Day to day | a rating: one line of 1–2 KB; 1,000 newly indexed photos: about 3 MB, 1 MB compressed (*estimate*, from the averages) |
| A change reaching the other computers | OneDrive's delay for a small file plus a few seconds (*to be measured* in phase 2) |
| Browsing, filters, search | each computer's own database, as today |

## Options considered

| Choice | Why or why not |
|---|---|
| **A OneDrive folder of change files and full copies** (chosen) | No cost and nothing to run; the data sits next to the photos; works wherever OneDrive syncs. Changes take as long as OneDrive does. |
| An Azure hub (PostgreSQL and App Service), the plan of 2026-12-28 | About $41 a month and a server to run and secure; changes in about a second. Only needed for the iPad, browsers and bots away from home. |
| The SQLite database itself in OneDrive | Corrupted when synced while open; two computers' versions can't be merged. |
| One file per change | Hundreds of thousands of files, on top of 260,000 photos and videos, against a suggested 300,000 for the sync app. |
| Files edited in place by several computers | OneDrive makes conflict copies when two computers change one file. |
| A data file in each photo folder | Decided against: 4,187 more files in the photo folders, readable by anyone a folder is shared with, rewritten at every full copy, and little added safety (a bad change would reach them too). |

## Build phases

Each phase ends with something that can be tried.

1. **Sync engine**, *built* (commit `91af3bb`): noting changes, the merging rules, ids, path translation, updating the
   local indexes. 15 tests with several copies of a library syncing through a stand-in hub, and measured on a copy of
   the real library.
2. **The library folder**: writing and reading change files (renamed into place, half-written files left for
   later), merging on each computer (when each row and field last changed), the clock rule, the "made first is kept"
   rule, ids for photos and folders, the format number, the README. Tested with several computers sharing a temporary
   folder, with files arriving late, out of order, twice and half-written. Then a trial between this PC and the
   kitchen PC through a test folder in OneDrive, on a scratch copy of the library, to measure OneDrive's delay.
3. **Full copies**: pieces and their lists, writing a copy (weekly, on request), joining and rebuilding from one,
   deleting old change files and pieces.
4. **Thumbnails and face pictures**: packs written by the indexing computer, the shared table of where each one is,
   copying into each computer's cache.
5. **In the app**: Settings › Share this library (start on the main PC, join on another, the folder); choosing the
   indexing computer, with its check; background jobs only on the indexing computer; when each computer was last
   heard from; only the text half of the search model on the others; warnings when the library folder isn't kept on
   the computer.
6. **Bots**: the MCP tools on the Remote access server, with a key per bot. Doesn't depend on phases 2–5, so it can
   be built at any point.

## Risks and open questions

- **OneDrive's delay**: changes move only as fast as OneDrive does, and not at all while it's paused (battery saver,
  metered networks, signed out, stuck). Each computer keeps working on its own database meanwhile; Settings shows
  when each computer was last heard from. Measured in phase 2.
- **The library folder freed up** by Windows (Storage Sense) or by hand: the app marks it "Always keep on this device"
  and checks.
- **App versions**: the files carry a format number. A computer whose app is older than the newest format written
  stops sharing (and keeps working on its own) until it's updated.
- **Migrations that change data** (resetting a column, emptying a table to look things up again): they run on every
  computer without being noted as changes. The indexing computer redoes the work they reset and shares the results.
- **A photo deleted on one computer** could be indexed again by the indexing computer if its OneDrive hasn't removed
  the file yet. The indexing computer doesn't add back a file another computer removed unless the file has changed.
- **Name changes made on any computer** reach OneDrive only through the indexing computer (they're shared rows it
  sends), since only it uses the OneDrive web session.
- **A computer copied from another's disk** would share its id: a computer that finds files in its own folder that it
  didn't write takes a new id.
- **Losing the OneDrive account itself** would take the photos and the library with it. An occasional copy of both on
  an external drive covers that; out of scope here.

## Later: iPad, browsers away from home, bots in the cloud

Not planned now. Two ways, both reading and writing the same library folder through OneDrive's API, as one more
computer would:

- **A native iPad app**: its own database, thumbnails from the packs, photos fetched when opened. Building one needs a
  Mac with Xcode, and an Apple Developer account ($99 a year) to keep it installed or share it through TestFlight.
- **A small server** (for browsers away from home and bots in the cloud): the Azure estimate of 2026-12-28 was about
  $41 a month (App Service on Linux and PostgreSQL); without PostgreSQL, about $25.
