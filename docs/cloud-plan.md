# Photo Gallery in the cloud

Status: plan, being built on branch `cloud`. Prices are Azure's pay-as-you-go retail prices for West US 2, read from
the Azure Retail Prices API on 2026-12-28. Timings marked *estimate* are still to be measured.

## Goal

- Nothing is lost if a computer dies, and no one computer has to be on.
- The main PC, the kitchen PC and the laptop all work with the same library, at home or away; the iPad later.
- AI bots can search the library from anywhere, including bots that run in the cloud.
- Photos and videos stay where they are, in OneDrive.

## Shape

```
                         Azure, West US 2 (about 30 ms from home)
   ┌───────────────────────────────────────────────────────────────────────┐
   │  PostgreSQL ◄────────── Photo Gallery Cloud ──────────► Blob Storage    │
   │  everything the app      (App Service, Linux)             thumbnails,  │
   │  knows; backups          sync · web app · bots            face pictures│
   └──────────▲─────────────────────────▲─────────────────────────▲─────────┘
              │ sync                     │ web app                 │ MCP
     PCs, each with its own copy     iPad, phones, browsers       AI bots
     (one of them is the worker)
```

### In Azure

- **PostgreSQL** (Azure Database for PostgreSQL, Flexible Server): the record of everything the app knows: ratings,
  albums, tags, people, edits kept in the gallery, and the indexing results (search index, text in photos,
  transcripts, places). Azure backs it up by itself: point-in-time restore to any second of the last 7 days (up to 35
  if asked), and optionally a copy of the backups in another region.
- **Photo Gallery Cloud** (App Service, Linux): one server that
  - keeps the PCs' copies in step (sync);
  - serves the web app that Remote access serves today, for the iPad, phones and any browser;
  - serves the bots' search tools (MCP);
  - asks OneDrive for short-lived links to full-size photos and videos, for devices without their own OneDrive copy.

  It keeps a working copy of the library in SQLite on its own disk, so it runs the same search code as the app,
  and rebuilds that copy from PostgreSQL (or a snapshot in Blob Storage) when it restarts.
- **Blob Storage**: the thumbnails (6 GB today) and face pictures, so devices without the photos never need to
  download a whole photo just to show a tile.
- **Key Vault**: the server's own secrets, such as its OneDrive sign-in.

### On each PC

The app as it is now, on its own copy of the database, kept in step with the cloud:

- Reading (browsing, filters, search, people, map) stays on the PC's copy, as fast as today.
- A change (a rating, an album, a tag, a name) is made on the PC's copy at once, sent to the cloud within a second,
  and arrives on the other devices a second or two later. Changes made offline go up when the PC is back online.
- Full-size photos and videos open from that PC's own OneDrive folder, which downloads them when opened if they're
  only in the cloud. Each PC's OneDrive folder can be in a different place: paths are translated.
- Thumbnails come from the PC's own cache, then from Blob Storage, and are made from the file only when the PC has it
  on disk anyway (so the laptop never downloads a 5 MB photo to show a tile).

### The worker

One PC at a time is the **worker**, the main PC by default. It does what needs Windows, a graphics card or the files:

- finds new and changed photos in OneDrive and indexes them (dates, places, the AI search index, text in photos);
- reads people and faces from OneDrive, and sends names and joins back;
- transcribes videos, makes thumbnails (and uploads them), publishes to OneDrive.

Its results go to the cloud like any other change, a kilobyte or two per photo. The cloud gives the worker job to one
PC at a time, for a few minutes at a time, renewed while that PC is on. If the main PC dies, the kitchen PC takes the
job over from its own copy. When no PC is on, everything still works; only new photos wait to be indexed.

### Sign-in

- People: Microsoft accounts, on a list of who may sign in (App Service Authentication in front of the web app).
- PCs: sign in once, like the OneDrive sign-in today; the app keeps the token in the Windows credential store.
- Bots: a key each, made and revoked in Settings, for search only (no changes) unless allowed.

## Why each PC keeps its own copy

From this PC a round trip to West US 2 takes about 30 ms (West US: 50 ms). Today the app reads its database in
microseconds: about 400 SQL statements, full-text search, and all 258,000 embeddings in memory (searched in tens of
milliseconds on all cores). If the app asked the cloud for everything instead:

- every screen that runs 10–20 queries would wait 0.3–0.6 s longer, and scrolling would wait for thumbnails over the
  internet;
- search would run on a 2-core server instead of this PC;
- nothing would work offline;
- and the app would have to be rewritten to talk to a server instead of its database (Another computer, today, is
  just the web app in a window).

So yes: replication. Each PC keeps a full copy (1.1 GB today) and only changes travel. The iPad, browsers and bots,
which can't keep a copy, use Photo Gallery Cloud's.

## How the copies stay in step

The sync engine lives in `PhotoGallery.Core/Sync` and works the same on every copy, including the cloud server's:

- **Change tracking**: triggers on each replicated table note which row changed, which columns, and when. They don't
  slow the app noticeably and need no changes to the code that writes.
- **Push and pull**: a copy sends its noted changes (the current values) and asks for everything newer than the last
  change it has. The cloud keeps one sequence of changes, so "newer than" is exact.
- **Latest change wins, per column**: if the laptop rates a photo while the worker updates its location, both
  survive. If two devices change the same thing, the later one wins. Deletes win over older changes.
- **A change not yet sent is never overwritten** by an older one coming back from the cloud.
- **New ids can't collide**: rows created on any device (albums, tags, people changes) get random 52-bit ids. Rows
  only the worker creates (folders, photos, places) keep counting up, since only one PC is the worker at a time.
  Tags get the same id on every device for the same name, so two devices making "Christmas" at once make one tag.
- **Paths are translated** between each PC's OneDrive folder and the cloud's form.
- **What's derived stays local**: each copy updates its own full-text index and in-memory embeddings from the changes
  it receives; those aren't sent.
- **Not sent**: each PC's own settings and sign-ins, its OneDrive sync position (a new worker starts its own), and caches.

## Costs

Pay-as-you-go, West US 2, per month (730 hours):

| Part | Size | $/month |
|---|---|---:|
| App Service, Linux, **B2** | 2 cores, 3.5 GB | 24.82 |
| PostgreSQL Flexible Server, Burstable **B1ms** | 1 vCore, 2 GB | 12.41 |
| PostgreSQL storage | 32 GB (the smallest) | 3.68 |
| PostgreSQL backups, 7 days | free up to the storage size, then $0.095 a GB | 0 |
| Blob Storage, hot, locally redundant | 7 GB | 0.13 |
| Data out of Azure | first 100 GB a month free | 0 |
| Key Vault | a few secrets | < 0.10 |
| **Total** | | **about $41** |

- Uploading the thumbnails the first time costs about $1.30 once (258,000 writes).
- Room to grow: App Service B3 (4 cores, 7 GB, $48.91) and PostgreSQL B2s (2 vCores, 4 GB, $49.64): about $103.
- Windows instead of Linux would cost about 4 times as much for the server (Windows B2: $109.50), which is why the
  cloud server runs on Linux.
- An Azure budget with an alert at, say, $60 a month is part of the deployment.

### Options considered

| Choice | Why or why not |
|---|---|
| **App Service, Linux** (chosen) | Managed: no operating system to patch, TLS certificates and sign-in built in, deployment slots. Its local disk is temporary, which is fine for a working copy that can be rebuilt. |
| Linux VM, B2als v2 ($27.45) | A real local disk, but patching and restarts are ours. The fallback if App Service's local disk proves too small or slow. |
| Container Apps | Costs more than App Service for a server that is always on; scaling to zero would mean a slow first request (loading the library and the AI model). |
| App Service, Windows | Would run more of today's code unchanged, but costs 4 times as much. |
| **PostgreSQL Flexible Server** (chosen) | Cheap at this size, always on, native point-in-time backups, ordinary SQL. |
| Azure SQL Database, serverless | Bills per second of use; with PCs checking in all day it would rarely pause, so it ends up costing more. |
| Cosmos DB, serverless | Very cheap at this volume, but its change feed is per partition, which makes an exact "everything newer than" harder. |
| The cloud server reading PostgreSQL directly | Would mean rewriting the 400 statements and the full-text search for PostgreSQL. A working copy in SQLite runs the code that exists. |

### Which subscription

The Visual Studio Enterprise subscriptions come with monthly credit, but Microsoft's terms limit them to development
and testing, and they stop when the month's credit runs out unless the spending limit is removed: the family's
library would go offline. A pay-as-you-go subscription is the right home for the real thing; a Visual Studio
subscription is fine for trying it out. Whether it lives in the company's directory or a personal one is your call.

## Performance

| | Today | With the cloud |
|---|---|---|
| Browsing, filters, search on a PC | its own database | the same (its own copy) |
| A change on one PC shows on another | only through Remote access | about 1–2 s (*estimate*) |
| Search from the iPad, a browser or a bot | only while the main PC is on, at home | any time, about 0.2–0.5 s (*estimate*: 30 ms there and back, the query's text through CLIP on the server's CPU, then 258,000 embeddings on 2 cores) |
| Thumbnails away from home | through the home upload (20 Mbps): about 0.5 s a screenful | from Azure: about 0.1–0.3 s a screenful (*estimate*) |
| First upload, once | | the library: 1.95 million rows, 967 MB of values (*measured*), about 7–10 minutes at 20 Mbps; thumbnails 6 GB: about 45 minutes |
| A new PC joins | | downloads the library, then writes about 17,000 rows a second (*measured*): about 2 minutes; thumbnails as they're seen |
| Noting changes for the hub | | about 0.1 ms more per write statement, 2.4 µs per row in a statement that writes many (*measured*) |
| Indexing new photos | | the same, plus a kilobyte or two per photo sent up |

## Front ends

- **PCs**: the Photo Gallery app, as now.
- **iPad, phones, any browser**: the web app that Remote access already serves, served from the cloud. On the iPad it
  can be added to the home screen. A native iPad app is possible later, but not needed to start.
- **AI bots**: MCP search tools (`search_photos`, `get_photo`, `find_similar`, `list_names`) at
  `https://<cloud address>/mcp`.

## Build phases

Each phase ends with something that can be tried.

1. **Sync engine** (no Azure, no cost), *built*: change tracking, push and pull, merging, ids, path translation,
   updating the local indexes (`PhotoGallery.Core/Sync`). Tested with several copies of a library syncing through a hub
   in memory (`SyncTests`), and measured on a copy of the real library.
2. **Hub service**: an ASP.NET Core service over PostgreSQL (push, pull, waiting for changes, the worker job,
   snapshots), run first against a local or a test PostgreSQL.
3. **The app joins the cloud**: Settings › Cloud: first upload, the worker job, what's waiting, joining from another
   PC; thumbnails from Blob Storage on PCs without the files.
4. **Photo Gallery Cloud**: the server parts of Core built for Linux (the Windows-only parts split out), CLIP's text
   half on the CPU, the web app with sign-in, thumbnails from Blob Storage, OneDrive links, the MCP tools.
5. **Azure deployment** (Bicep): PostgreSQL, App Service, Storage, Key Vault, the budget alert; then a test restore of
   a backup.

## Risks and open questions

- **Clocks**: "latest wins" trusts the devices' clocks; Windows keeps them right by itself. A device whose clock is far
  off is refused until it's fixed.
- **App Service's local disk** on Linux isn't documented clearly; measured in phase 4, with the VM as the fallback.
- **The server's OneDrive sign-in**: needed only for full-size photos on devices without OneDrive (read-only).
  Publishing to OneDrive stays with the worker.
- **Family data in Azure**: encrypted at rest by default, and reachable only through sign-in; the PostgreSQL server
  accepts connections only from the cloud server.
- **Schema changes**: a new app version that adds a column must reach the cloud server too; copies on an older
  version keep working and leave the new column alone.
- **Migrations that change data** (resetting a column, emptying a table to look things up again): today every copy
  would send what its migration changed. Phase 3 makes only the worker send them; the other copies migrate quietly and
  then take in everything again from the hub.
