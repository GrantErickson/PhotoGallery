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
- **Any computer works on the files it has on disk** and adds new photos it sees. One computer, **the computer in
  charge**, also removes photos that are gone and runs the jobs that use outside services; only a computer that has
  downloaded the entire Pictures folder can be in charge.
- **No data files in the photo folders.** Everything the app shares lives in its own folder.

## Shape

```
                  OneDrive (your account)
   ┌──────────────────────────────────────────────────────────────┐
   │  Pictures\ …             the photos and videos, as today      │
   │  Apps\Photo Gallery\     the shared library                   │
   │     computers\<each>\    change files and thumbnail packs,     │
   │                          one writer each                      │
   │     copies\              full copies, weekly or on request     │
   └────────▲───────────────────────▲───────────────────────▲──────┘
            │                       │                       │
        Main PC                 Kitchen PC               Laptop
        all photos on disk;     photos when opened;      photos when opened;
        in charge: removes,     works on the photos      works on the photos
        OneDrive, copies        it has                   it has (not on battery)
```

Each computer keeps its own database, as today, so browsing, filters and search stay as fast as now and work offline.
Only changes travel. The database file itself never goes into OneDrive: SQLite files get corrupted when they're synced
while open, and two computers' versions of one file can't be merged.

## The library folder

`Photo Gallery Database`, in the library's photo folder (`OneDrive\Pictures\Photo Gallery Database`), so the photos
and what's known about them travel together: a computer with that photo folder in its library uses the library from
it by itself, a new one without asking. (Until 2026-12-31 it was a folder of its own, `OneDrive\Apps\Photo
Gallery\Library`; the computer in charge moves that one in, and each computer moves its own change files into the new
kind.) The indexer and the folder watcher skip it. It holds names, face positions, ratings, captions, the text found
in photos and what's said in videos, so anyone the photo folder is shared with can read them.

```
Pictures\Photo Gallery Database\
  library.json                   which library this is (when and where it was shared) and the format
  README.md                      what's here and how to read it, for people and AI
  computers\
    Kitchen-3f2a\                written only by that computer
      computer.json              its name, when it last wrote, how far it has read each other computer
      changes-000000042.jsonl    its changes since the last full copy, added to in numbered batches
      thumbs\
        000117.pack              thumbnails it made, about 1,000 a pack
  copies\
    2026-12-27-030000.000-Main-3f2a.json  a full copy: its pieces, and the last batch of each computer it includes
    Media-<hash>.jsonl.gz        pieces of the copies, named by their content, shared between copies
```

The rule that keeps OneDrive out of trouble: **every file has one writer.** OneDrive only makes conflict copies when
two computers change the same file, so it never has to here. The merging happens in the app, from what the files say.

- Each computer has one change file it adds to: a batch a few seconds after a burst of changes stops (or every minute
  in a long one), ending with a line that gives its number and how many changes it has. A reader takes in only whole
  batches, so one OneDrive has brought only part of waits, and remembers where the last one ended, so the next read
  starts there. (Until 2026-12-31 each batch was a file of its own: hundreds of files came and went every day.)
- A batch cut short by a crash is cut off before the next is added. A database copied to another computer, still
  writing as the same one, is told apart by a writer mark in each batch's last line: the copy takes a new id.
- After each full copy a computer starts a new change file (also once one reaches 16 MB). The old one goes once the
  copy has it and every other computer heard from in the last 35 days has read it, so each computer deletes about one
  file a week. One away longer rebuilds from a copy. The four kept copies are the restore points. *Tidy up the shared
  folder*, in Settings on the computer in charge, writes a copy and deletes at once. A computer still joining isn't
  known yet, so it can't hold files back: if a newer copy appears while it joins, it starts again from that one, under
  the same id.
- A full copy is a few dozen pieces: the search data, the photos with what's kept about each of them, every smaller
  table together, and the big ones of their own. A photo's rows go in its photo's piece, so a piece only changes when
  something about its photos did. The computer in charge deletes pieces no kept copy lists any more.
- A few hundred files in all. Microsoft has suggested no more than 300,000 items for the OneDrive sync app, and the
  photos and videos already come to about 260,000, so one file per change was ruled out.

## What's in the files

JSON lines with the database's own table and column names, times as readable UTC, and paths in their shared form
(`{OneDrive}\…`). A change file:

```
{"segment":42,"computer":"Kitchen-3f2a","format":2,"made":"2026-12-29T10:14:05.120Z"}
{"table":"Media","key":[123456],"at":"2026-12-29T10:14:03.512Z","set":{"Rating":5},"born":"2026-12-29T09:00:00.000Z Main-1a2b","rest":{"Path":"{OneDrive}\\Pictures\\2019\\Germany\\IMG_2041.jpg", …}}
{"table":"AlbumMedia","key":[903512345678901,123456],"at":"2026-12-29T10:14:04.007Z","new":{"SortOrder":12}}
{"table":"MediaTags","key":[123456,2718281828459045],"at":"2026-12-29T10:14:04.900Z","deleted":true}
{"batch":42,"changes":3,"written":"2026-12-29T10:14:05.130Z","writer":"e5ebddd87e7f"}
```

- `set`: the fields that changed, at the line's time. `rest`: the row's other fields, so a computer that doesn't have
  the row yet can make it, and `born`: when and where the row was made. `new`: a new row. `deleted`: a row removed.
  `times`: a field that changed at another time than the line's.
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
- **Merging, per field, latest wins**: if the laptop rates a photo while the main PC updates its location,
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
- **Ids can't clash**: rows made on any computer (albums, your places, name changes) get ids made from the time and
  random bits. *Built.* Rows that have a name of their own get an id made from it, the same on every computer: a tag
  from its name (*built*), and a photo or folder from its path, a person from OneDrive's id for them, an OpenStreetMap
  place from its key (*new*). So two computers adding the same new photo make the same row, and their details merge.
- **Two rows for the same thing** anyway (an id made from a name was already taken here by something else): the row
  made first is kept on every computer, the other removed with what hangs off it. *New: today the hub's row wins.*
- **Paths** are translated between each computer's OneDrive folder and the shared form. *Built.*
- **What's derived stays local**: each computer updates its own full-text index and in-memory search data from the
  changes it reads. *Built.*
- **Not shared**: each computer's own settings, sign-ins, OneDrive sync position, and caches; and whether each photo is
  on its disk (today a field of the photo's row, which two computers would keep flipping).
- On each computer only the copy of the app that holds the background-work lock reads and writes the library folder.

## Full copies

- Written by the computer in charge weekly, or when asked in Settings. The first one is written when sharing starts.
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

A computer can't make a thumbnail without the photo, so each computer shares the thumbnails it makes from the photos
it has; the computer in charge, with every photo, makes all the rest.

- Packs of about 1,000 thumbnails (about 23 MB each, about 260 packs for 6 GB), not 260,000 single files, in the
  folder of the computer that made them.
- Only a thumbnail no pack has yet (or one that's out of date) goes into a pack, so two computers don't both share the
  same photo's.
- Packs are never edited. A thumbnail made again (an edit, a rotation, a new version of the file) goes into a new
  pack. A pack with no thumbnail left in it is deleted by the computer that made it, hourly or on *Tidy up the shared
  folder*, once nothing about thumbnails waits to be written out from there and every other computer heard from in
  35 days has caught up with it (so no row anywhere still points to the pack). The newest is kept, so its number
  isn't used again; a computer whose own pack is gone packs what was in it again. *Built* (2026-12-30). Packs mostly
  made of replaced thumbnails, rewritten during a full copy: *still to do*.
- Which pack holds each photo's thumbnail, and which version of the photo it shows, is a shared table, so it
  travels with the other changes. A computer showing a photo takes a pack's thumbnail if it shows the photo as it is
  now; an older one only while it can't make one itself, until it can. *Built* (phase 4). A row is deleted and made
  again when its thumbnail is packed again, not updated: an update carries only the columns that changed, so the same
  photo packed on two computers at once merged into one computer's name with the other's pack number (fixed
  2026-12-30).
- Each computer keeps the packs and copies thumbnails into its own cache as it shows them. A laptop short of space
  can leave the packs online-only and download one the first time it shows a photo from it.
- Face pictures (14 MB today) go the same way (*still to do*).
- Motion clips of live photos stay per computer, fetched when played, as today.

## On each computer

- **Kept on disk**: its database (1.1 GB today), the change files, the thumbnail packs (6 GB), and the text half of
  the search model (237 MB). The app marks the library folder "Always keep on this device" (`attrib +p`) and warns
  if it stops being so.
- **Photos and videos**: online-only unless you keep them on the computer (the one in charge keeps them all). One
  downloads when you open, edit, email or copy it; OneDrive's Files On-Demand does this when the app reads the file.
  Windows may later free up photos you haven't opened in a while.
- **Nothing reads online-only photos in bulk**, or it would download the whole library: the app already skips them
  when indexing, making thumbnails, finding duplicates and in every background job.
- **Anything that changes a file** (rotating, saving an edit as a copy, deleting) works as today on any computer.
  OneDrive carries the file, and the computers that have it pick up the result.
- **The same library folders on every computer**: a computer that joins takes the folders of the library it joins.

## Who does the work

**Any computer, for the photos it has on disk** (and only for them):

- adds new photos it sees; one that's only in OneDrive is added from its name alone (a date from the name, if it has
  one), and those details give way to real ones from any computer that has the file, whenever they arrive;
- reads a photo's details (date, place, camera) once the photo is on disk;
- makes the search data, reads text in photos, rates sharpness, transcribes videos, makes thumbnails and face
  pictures.

Each computer chooses which of these it does, in Settings, and does none of them on battery. Because the files don't
change, it doesn't matter which computer does the work: two computers doing the same photo get the same result, and
each result is tied to the file's size and time, so a file that does change is done again.

**The computer in charge**, one at a time, also:

- removes photos that are gone (a computer that doesn't sync some folders would otherwise think their photos were
  deleted, and remove them everywhere). One it had on its disk goes as soon as its file does. One it never had may
  still be on its way (another computer added it, and the change came before OneDrive brought the photo), so it goes
  only once it has been missing for a week; *built*;
- reads people and tags from OneDrive, and sends name changes made on any computer back to it;
- publishes albums, tags, captions and favorites to OneDrive;
- looks up places from OpenStreetMap, compresses videos, works out estimated dates and locations;
- writes the full copies;
- catches up on whatever the others haven't done, so every photo is fully done in the end.

- **Who can be in charge**: only a computer where every library folder is set to "Always keep on this device" and no
  file in it is online-only. The app checks when it's chosen and before each run of the jobs above, and stops them
  (with a warning) while files are online-only.
- **One at a time**: which computer is in charge is part of the shared library. Choosing another hands it over once
  the first reads the change. A few minutes of both at once does no harm.
- **If the main PC dies**: another computer (which already has the library) downloads the whole Pictures folder and
  takes charge. Nothing is lost; meanwhile the others keep adding and working on the photos they have.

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
| A change reaching the other computers | 5 seconds after the last of a burst, plus OneDrive's delay for a small file (*measured* without OneDrive: 17 ms from file to the other app; OneDrive's delay *to be measured*) |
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
2. **The library folder**, *built* (commits `0845444` and `d77de45`): writing and reading change files (renamed
   into place, half-written files left for later), merging on each computer (when each row and field last changed),
   the clock rule, the "made first is kept" rule, ids made from names (only once a library is shared; one that isn't
   numbers its rows as before), whether a photo is on disk kept per computer, the format number, the README; and the
   indexer's part: any computer adds what's new and reads the files on its disk, a file only in OneDrive is known by
   its name until a computer that has it reads it, and only the computer in charge removes. Tested with several
   computers sharing a temporary folder, with files arriving late, out of order, twice and half-written (33 tests).
   *Still to do:* a trial between this PC and the kitchen PC through a test folder in OneDrive, on a scratch copy of
   the library, to measure OneDrive's delay.
3. **Full copies**, *built* with phase 2: pieces and their lists, writing a copy, joining and rebuilding from one,
   deleting old change files and pieces; writing one weekly came with phase 5.
4. **Thumbnails**, *built*: each computer packs the thumbnails it made from photos on its disk that no pack has as
   they are now; the shared table says which pack holds each, and which file and edit it shows; a computer showing a
   photo takes a current one from a pack before making one, and an out-of-date one only while it can't make one
   (marked, so it's made again once the photo is on its disk). Adds database version 28 (the ThumbPacks table): if
   main gets a version 28 first, this one is renumbered at the merge. Tested with two computers sharing a temporary
   folder, through edits made on either (35 tests in all).
   Packs no thumbnail is in any more are deleted once every computer has caught up (2026-12-30).
   *Still to do:* face pictures in packs, and rewriting packs mostly made of replaced thumbnails during a full copy.
5. **In the app**, *partly built*: Settings › Share this library (start on the main PC, join on another, rebuild a
   computer that was away too long, each computer and when it was last heard from, putting this computer in charge
   with its check); the library folder set to "Always keep on this device"; this computer's changes written once
   they stop coming for 5 seconds (or after a minute of them), the others' taken in as they arrive (watching the
   folder, and every minute), and what they changed shown (views, thumbnails, similar photos); thumbnails packed a
   few packs at a time; on the computer in charge, a full copy every week and old files let go; the jobs that use
   outside services (OneDrive's people and tags, publishing, place names, compressing videos, estimated dates and
   locations) and removing a library folder only on the computer in charge. A joined library takes the old one's
   place the next time the app starts (the old database kept, renamed; caches under the old ids cleared). Tried in
   the app with two copies on scratch data on this PC (`PHOTOGALLERY_DATA` or `--data` gives each its own data
   folder): sharing, joining, handing over charge, and ratings each way, which arrived about 5 seconds after they
   were made. Sharing first keeps a copy of the database as it was (`gallery.before-sharing-….db`), the way back
   until there's a *stop sharing*. Merged into main on 2026-12-29.
   *Still to do:* which work each computer does, and none on battery; only the text half of the search model on
   computers that don't make search data; a warning when the library folder stops being kept on the computer; the
   library folders themselves shared (each computer keeps its own list now, taken from the full copy when joining).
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
  computer without being noted as changes. The computers redo the work they reset (each for the photos it has) and share the results.
- **A photo deleted on one computer** could be added again by another computer whose OneDrive hasn't removed the file
  yet. For two days after it hears of the removal, a computer doesn't add the file back unless it has changed since;
  after that, a file still there is added again (put back from the recycle bin, say). *Built.*
- **Name changes made on any computer** reach OneDrive only through the computer in charge (they're shared rows it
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
