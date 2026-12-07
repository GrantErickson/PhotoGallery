# Photo Gallery for the family

The plan as decided on 2026-11-28; it replaces the 2026-11-26 one, which started with a web app reached through
Cloudflare. Step 1 is built (Settings › Publish to OneDrive); steps 2 and 3 are not.

## What's decided

- **Step 1: publish to OneDrive.** Photo Gallery writes what you add here into OneDrive itself. The family then use
  OneDrive's own website and iPhone app, which they may already have. Nothing is hosted, nothing goes through the
  20 Mbps upload, and it works while the PC is off. Tested on 2026-11-26 (see the OneDrive research in
  [plan.md](plan.md)):
  - **Captions on videos.** OneDrive's player shows them under CC, on the website and in the iPhone app. This is the
    big one: 6,681 videos have spoken transcripts.
  - **Tags** you add here. They're shown with the photo's details.
  - **Albums** made here, as OneDrive albums, which you can share with family from OneDrive.
  - **Favorites**: photos with at least so many stars. These are only your own favorites in OneDrive; family don't
    see them.
  - **People names and joins** already go to OneDrive.
- **What OneDrive can't take**:
  - **Search.** OneDrive's photo search matches what photos look like, not words. Tags, descriptions and captions
    aren't searched: `pgtesttag` found all four test photos, not just the tagged one, and a word only in a video's
    captions found photos of Africa instead (it matched "Zanzibar"). So searching what was said, the text in
    photos, people together, places by name and so on needs Photo Gallery itself: step 2.
  - **Dates and locations.** Neither OneDrive's website nor any call it makes changes a location. Its code has a call
    for the date taken, but the website doesn't offer it, and it hasn't been tried.
- **Step 2: Photo Gallery on the web, for search.** The PC serves the web app, straight on the home network and
  through Cloudflare from away, with two logins. That's the previous plan, kept below.
- **Step 3: an iPhone app**, only if the web app on the phone isn't enough now that OneDrive's app covers browsing.

## Step 1: publish to OneDrive (built 2026-11-28)

### What family see
- **Sharing is done in OneDrive.** Share an album (view only) with each family member's Microsoft account, from
  OneDrive's website or app. They find it under Shared, and in their own OneDrive app.
- **Share, on an album here** (built 2026-12-06), gets there in one step. It puts just that album in OneDrive, even
  with Settings › Albums off, and opens it on OneDrive's website (the album's `webUrl`, only if it's OneDrive's own
  address). Photo Gallery makes no sharing call itself. The album stays chosen (table `AlbumsToPublish`) and in step
  from then on.
- **What they see in it**:
  - the photos and videos;
  - the captions;
  - the tags, with the details.

  To check with a real share (see *Check these first*).
- **An album holds its own copies.** OneDrive keeps a separate copy of each photo in an album, with its own id.
  Tried on 2026-11-28:
  - **The copy takes the captions and tags the photo has when it goes in.** So captions published now also show in
    albums you make later, in OneDrive or here. Photo Gallery puts an album video's captions up before it makes or
    adds to the album.
  - **Later changes don't reach the copy.** A video re-transcribed, or a tag added, after it went into an album changes
    the photo itself but not the album's copy.
  - Photo Gallery matches the copies to the originals by name and size, to take them out or set the cover.

### What's published
| From Photo Gallery | To OneDrive | When it changes here |
|---|---|---|
| A video's transcript, if it has speech | A caption track, "Photo Gallery transcript", in the transcript's language | Re-transcribed, or the file changed (compressed): the old track is deleted and the new one uploaded |
| Tags you added (not OneDrive's own) | The photo's tags | Added and removed to match |
| An album | A OneDrive album with the same name and photos (and cover, if you chose one) | Renamed, photos added or removed, cover changed, deleted: OneDrive's album follows |
| Photos with at least N stars | Your OneDrive favorites | Rated lower or unrated: no longer a favorite |

### How it works
- **One way, and only its own.** Photo Gallery remembers what it published (in the database), and only ever changes
  or removes that. Captions, tags and favorites made in OneDrive are left alone, and nothing comes back from OneDrive
  into Photo Gallery (apart from what's read today: OneDrive's tags and people). Albums are the exception: linked
  both ways (below).
- **It sends what changed.** Every few minutes, and when a setting changes, it compares what should be in OneDrive
  with what it published, and sends the difference.
- **Gently.** One change every two seconds or so. The first captions (about 6,700 videos) take about 5 hours, in the
  background.
- **Through the OneDrive web sign-in** (Settings › Live Photos and people), the same one people names use. Its token
  stays in memory; it's never written anywhere.
- **Off until turned on**, in Settings › Publish to OneDrive, each part on its own.
- **When OneDrive refuses something** (a language it doesn't take for captions, say), that item is set aside with the
  reason, and Settings offers to try again. When OneDrive can't be reached, everything waits.
- **An album deleted in OneDrive** isn't made again. Settings says so, and offers to publish it again. (When the
  Graph sign-in is there, albums are linked both ways instead, and it's deleted here too: see below.)
- **Only the copy of Photo Gallery doing the background work publishes**, so two copies open on the same data don't
  publish twice.

### Albums linked both ways (built 2026-12-06)
- **Albums made in OneDrive come here** (`OneDriveAlbumSync`), and from then on are like ones shared from here:
  chosen (`AlbumsToPublish`), so what changes here goes to OneDrive. What changes in OneDrive comes here: photos put
  in or taken out, the name (OneDrive's wins if both changed), and deleting it.
- **Each side's changes only.** Both directions compare with what both last had (`PublishedAlbums`,
  `PublishedAlbumMedia`, which now also gets the copy id of every photo that came from OneDrive), so neither echoes the
  other's.
- **Read through Graph** (Files.Read), never the web session: `GET /me/drive/bundles?$select=id,name,eTag,bundle,mediaAlbum`
  (an album has `bundle.album`; Graph leaves `bundle` out unless `eTag` and `mediaAlbum` are asked for too), then
  `GET /me/drive/items/{id}/children?$select=id,name,size`. Every request names its fields, so no download links come
  back. An album whose eTag and count haven't changed isn't read again for an hour.
- **Copies to photos by name and size**, as for publishing (OneDrive names a second copy "IMG_1 1.jpg"). Of several
  matches, one the album doesn't have yet, one already in the album here, one OneDrive has an id for. A photo with no
  OneDrive id yet is looked up by its path. One that isn't here stays in OneDrive's album and is counted.
- **Left in OneDrive**: its automatic albums ("Your weekend recap (…)", "Sunday, June 4, 2017"), and bundles that
  aren't albums ("Shared items …").
- **Deleted only when really gone**: not in the full list, and 404 when asked for by its id.
- **What OneDrive shows from before a change isn't taken as a change.** An album publishing just changed is left for
  three minutes, and one it deleted isn't brought back for an hour.
- Tried on 2026-12-06 against a copy of the real database: the two albums made in OneDrive came in with every photo
  matched, the shared one's 25 copies were found, and publishing then had nothing to send.

### It's undocumented
These are the calls OneDrive's own website makes, recorded while you made the same changes there, so Microsoft can
change them at any time. If one stops working, publishing pauses with the error in Settings, and nothing else in
Photo Gallery is affected.

### Tried on the real OneDrive (2026-11-28)
The publisher ran against throwaway test photos and a test video, with a scratch database, then took everything back:
- captions uploaded, replaced when the transcript changed, and deleted;
- a tag added and removed;
- a favorite added and removed;
- an album made, a photo taken out, renamed, its cover set and changed, and deleted.

## Check these first
1. **Sharing**: share an album with one family member. On their phone, check the album, the captions and the tags.
2. **The Windows Update restart** (for step 2): does Photo Gallery come back without anyone signing in?

## Step 2: Photo Gallery on the web, for search (later)

### The setup
- **Your PC stays the server.** It's always on, and it keeps the database, the index and the AI work (search by
  description, transcripts, text in photos). Every other device asks it.
  - **Not a database in the cloud.** A SQLite file in OneDrive gets corrupted when two computers write to it. A hosted
    database would turn every query into a trip over the internet, and search would have to be rewritten.
  - **Not the database file over a network share** either. SQLite's WAL mode can't work across computers.
- **At home: straight to the PC.** Photo Gallery on another computer (*Another computer*) connects to
  `https://<pc name>:47813` over the home network, as it does today.
- **Away from home: Cloudflare Tunnel with Cloudflare Access.** The PC gets a normal web address
  (`photos.<your domain>`). In a browser, family sign in with a code sent to their email. They install nothing, and no
  ports are opened on the router. It's free for under 50 users.
- **Full images and videos come from OneDrive when away from home**, not through the home upload.
- **Two logins**: *View* (browse, search, watch, download; it changes nothing, not even stars) and *Change*
  (everything remote access can do today with "Let them change things too").
- **The database is backed up to OneDrive.**
- **Photo Gallery isn't a Windows service.** It starts when you sign in, and Windows signs back in after an update.

### Your 20 Mbps upload
20 Mbps is about 2.5 MB/s at best. Away from home, everything the PC sends goes through it; at home it isn't used.

| What | Size | Over 20 Mbps | Plan away from home |
|---|---|---|---|
| The timeline list (256,113 items) | ~1.5 MB | under a second | Kept on the device; only fetched again when the library changed |
| A screenful of thumbnails | 1–2 MB | about half a second | Kept on the device after the first time |
| A photo at screen size | 300–600 KB | 0.15–0.3 s | From the PC; the next one loads ahead |
| A photo zoomed to full size | 2–8 MB | 1–3 s | From OneDrive |
| A video | 4–50 Mbps | 1080p barely, 4K can't play | From OneDrive |
| Downloading an original | anything | minutes for a big video | From OneDrive |
| The weekly backup | ~344 MB | 2–3 minutes | At night |

OneDrive's own uploads share it too (compressed videos replacing their originals, published captions), so run big
batches overnight.

### The work (about a week)
1. **Two logins.** Settings › Remote access gets two passphrases, *View* and *Change*, replacing "Let them change
   things too". A session remembers which one it signed in with; the web app hides what it can't do; changing a
   passphrase signs out everyone who used it.
2. **Cloudflare.**
   - The app: the public name is accepted by the host-name check (today only this PC's names are, the guard against
     DNS rebinding). Behind the tunnel every request comes from cloudflared on this PC, so the lockout after wrong
     passphrases uses `CF-Connecting-IP`, only for those connections. Cloudflare Access's token
     (`Cf-Access-Jwt-Assertion`) is checked on every request through the tunnel.
   - You (about an hour): a domain on Cloudflare; cloudflared as a Windows service with a tunnel from
     `photos.<your domain>` to `https://localhost:47813` ("No TLS Verify", since the PC's certificate is self-made);
     an Access application allowing the family's email addresses with one-time codes and month-long sessions.
   - In a browser away from home, family sign in twice (the emailed code, then the passphrase); both last a long time.
     Cloudflare decrypts the traffic at its edge.
3. **Full images and videos from OneDrive away from home.** The device asks the PC; the PC asks OneDrive (Graph, its
   read-only sign-in) for a short-lived link to that one file; the device plays or downloads from there.
   `GET /api/media/{id}/source?use=play|full|download` answers with the address. The PC sends the file itself when
   there's no link (not uploaded yet, not signed in, a Live Photo video kept only on the PC). At home everything comes
   from the PC.
4. **Thumbnails kept on each device.** Thumbnail addresses carry a version (changed with the file or its edits) and
   are cached for a year. An installable web app (manifest and service worker) keeps up to 500 MB of them and
   browses what's cached offline. The list comes again only when the library changed (an ETag).
5. **Coming back after a restart.** A setting to start Photo Gallery at sign-in, and Windows' "Use my sign-in info to
   automatically finish setting up after an update". When the PC can't be reached the web app says so.
6. **Backups to OneDrive.** A compressed snapshot of the database (1.1 GB → 344 MB, 11 seconds) and `settings.json`
   every night at 3 am, kept on the PC outside OneDrive (the last 7, about 2.4 GB); weekly, the newest is copied into
   the OneDrive folder (the last 2). Thumbnails, the AI models and the sign-in aren't backed up. Restore from Settings
   or the CLI.

### Risks
- **Cloudflare's free-plan terms** say its network is for web pages and may limit an account used mostly for video or
  large files, Tunnel included. With full images and videos coming from OneDrive, what's left is thumbnails and
  screen-size photos at family volume, so the risk is low. Fallbacks: Tailscale (free for 6 users, installed on each
  device) or a port forwarded on the router.
- **One PC.** During a restart, nobody away from home can search; OneDrive's app still works.

## Step 3: an iPhone app (only if needed)
Capacitor around the same web app (`src/PhotoGallery.Remote/web`), built with Capawesome and handed out through
TestFlight.
- **Getting past Cloudflare Access.** The app's pages live inside the app, so Access's cookie doesn't reach the PC.
  A Cloudflare *service token* fixes it: the app sends `CF-Access-Client-Id` and `CF-Access-Client-Secret` with every
  request, through Capacitor's native HTTP (no CORS preflight for Access to turn away). Videos and full-size images
  come from OneDrive links, which need no token.
- **The token isn't built in.** Photo Gallery's Settings shows a setup code (QR) with the address and token; the
  phone scans it once and keeps it in the Keychain. A lost phone: make a new token in Cloudflare.
- **The rest**: thumbnails cached on the phone (up to 1 GB), a phone layout (grid, swipe viewer, transcript as a
  sheet, search at the top), an API version check, Live Updates for the web app.

## Not now
- **Working while the PC is off** beyond what OneDrive's app gives: a small always-on PC as the server
  ($400–700), or a cloud server ($50–150 a month), neither worth it for a family.
- **Descriptions.** OneDrive takes a description per photo (up to 1,024 characters, shown with the details), but
  Photo Gallery has no descriptions to send yet.
- **Family adding their own photos**: a shared OneDrive folder, later.

## Sources
- Tailscale pricing (6 free users): https://tailscale.com/blog/pricing-v4
- Cloudflare Zero Trust plans (free under 50 users): https://www.cloudflare.com/plans/sase-zero-trust.md
- Cloudflare's video and large-file terms, and Tunnel:
  https://developers.cloudflare.com/fundamentals/reference/policies-compliances/delivering-videos-with-cloudflare/
