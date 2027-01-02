# Photo Gallery

A fast Windows desktop gallery for a large local photo library — built for a quarter-million photos and videos in a
OneDrive-synced `Pictures` folder. It finds things by what's in them, not just by file name: people, places, text in
photos, what was said in videos, and what a photo looks like. The AI work runs on your own PC.

Your files are never changed unless you ask (edit and save, or delete). Ratings, tags, albums and everything the app
works out live in its own database.

## Features

### Browsing
- **Timeline** of every photo and video, newest first, with day badges and a year/month jump list that follows the
  scrolling. It stays smooth with 250,000 items.
- **Photos without a date of their own** (scans, pictures saved from messages or the web, copies with the metadata
  stripped) go where they belong instead of where their file was copied:
  - A day in the name counts: *Wedding Rehearsal 2000-06-01.mp4*, *2009-12-12 064.jpg*, a WhatsApp
    *IMG-20200805-WA0001.jpg* (noon that day, or the file's own time when that's on the day).
  - Otherwise the file's time, the earlier of when it was created and last written, and it never moves later: changing
    a file (OneDrive rewrites a photo's time when it's made a favorite there) doesn't send it to the top.
  - Then, on this PC after photos are compared, a date is estimated from the surest clue there is: a **copy** of a
    photo that has its date (the same picture and shape, saved again) takes that date and sits next to it; one between
    its **numbered neighbours** in the folder (IMG_0041 and IMG_0043, or the other half of a Live Photo) goes between
    them; one in a folder named for a **day** its dated photos were taken goes at noon that day. A year folder
    (*Camera Roll\2001*) has the last word. Tried on photos with dates, by hiding them: numbered neighbours were within
    a day 99.6% of the time. Photos that only look alike, and locations, were no guide, so they aren't used.
  - The viewer's details say where a date came from. Estimates are never written to the files.
- **Change a date that's wrong**: *Change the date…* under the date in the viewer's details, or select photos ›
  *Date*:
  - **Move them all by the same amount**, for a camera whose clock was wrong: give the right date and time for the
    first of them, and the rest keep their order and the time between them.
  - **Give them all the same date**, for scans or a clock that was never set: they keep their order, a second apart.
  - A Live Photo's video moves with its photo. *Put back* gives them the dates they had before.
  - The new date wins over the file's own, goes to your other computers, moves the photo in the timeline, and
    approximate locations are worked out again for it.
  - **It's written into the file too**, so other apps see it (Explorer does): JPEG, HEIC, PNG, TIFF and raw
    photos, and MOV and MP4 videos. Only the date's bytes change, in place where the file has a date already (a few
    dozen bytes), and the file keeps its modified date. A photo without one gets it added: a scan's JPEG or PNG grows
    by a few hundred bytes. A PNG also gets it as XMP, which is where Windows looks. Each file is checked after: if
    anything else in it reads differently (size, camera, location, its Live Photo video), it's put back as it was and
    the date is kept in Photo Gallery only, as it is for other kinds (AVI, BMP…). The viewer's details say which.
  - In a shared library the computer in charge writes the files, as it has them all, so two computers never change one
    file at once. OneDrive then uploads each changed file again.
  - Dates go from 1900 to now: outside that, a date read from a file is taken for a clock that was never set.
- **Adjustable tiles** (slider or Ctrl+mouse wheel), cropped around faces. Video tiles play a preview in place.
- **Stars without opening a photo**: right-click a photo (or a selection) › Rate › ★ to ★★★★★ or Clear rating, or
  press 1–5 (0 clears) on the selected photos.
- **Copy or drag into other apps**: Ctrl+C (or right-click › Copy) copies the photos and videos themselves, to paste
  into PowerPoint, Word, a chat or a folder; or drag them there (from the viewer too). Ctrl+Shift+C copies their paths.
  - JPEG, PNG, GIF and BMP photos go as they are, and so do videos.
  - HEIC, RAW and other photos, photos stored sideways, and photos with edits kept in the gallery go as an upright
    JPEG that looks as it does here, with the date taken, camera and the file's own location.
  - One photo is copied as a picture too, for apps that only take pictures.
- **Email photos**: Email (on the selection bar, in the viewer, or right-click) starts an email with them attached,
  through Windows' Share window: choose Outlook there. **Smaller, quick to send** makes photos up to 2,048 pixels across
  (sharp on any screen, and many fit in one email); **Full size** sends them as Copy does. Videos go as they are.
- **Filters** on every gallery: photos or videos, **quality**, Live Photos only, utility shots (none / with / only), and
  **people** (photos with everyone you pick, chosen from face avatars).
  - The **quality** button holds what goes with how good: good / great / best photos, **one per moment**, **best first**
    (the best photos first instead of by date, in an album too) and only photos you've rated (1–5 stars and up). It
    says what's chosen, e.g. *Best photos · one per moment*.
  - Choosing good, great or best turns one per moment on too, since a burst's shots look alike and would all pass; back
    to any quality turns it off again, unless you turned it on yourself.
  - **Your stars count as quality**: a photo you've rated goes by its stars instead of the model's score, ★★★ good,
    ★★★★ great, ★★★★★ best, and one or two stars is never good. Best first ranks them the same way.
  - Changing a filter (or a search's sort, or the tile size) **keeps your place**: the selected photo stays selected,
    where it was on screen, so e.g. going from *Best photos* to *Good photos* shows more around it. Without a selection
    the photo in the middle stays put. When a filter hides that photo, the nearest one in time (in its moment, if it
    has one) takes its spot, and turning the filter off again brings the photo back there. Best first starts at the top
    unless a photo is selected; turning it off goes back to where you were.
  - The change is animated so you can follow it: the photos that stay glide to their new places, new ones fade in, and
    a selected photo a filter hides fades away where it was. Off when Windows' *Animation effects* are off.
  - **What the filters hide between photos**: point at a photo (or select one) and **+n** on it says how many photos
    the filters hide between it and the next one shown. Click it to open them right after it, one per moment, a little
    smaller and with a dashed outline, e.g. to see whether there are other good ones around a photo you like. **Fold**
    hides them again, and so does changing a filter. Not with Best first.
- **Quality: find the best photos fast**, say to pick a year's best for a family calendar: the timeline with *Best
  photos*, perhaps with the family in the people filter, then scroll to the year. Each photo is judged on this PC for how
  good it looks by LAION's aesthetic predictor, trained on people's 1–10 ratings of photos, from the same CLIP
  embedding as similar photos (no other model; the whole library takes a second or two).
  - Everyday photos score about 4–5. **Good** is 4.9 and up (about the best quarter of a library), **great** 5.15
    (about one in ten), **best** 5.4 (about one in thirty).
  - It favours well lit, well composed photos: posed groups, faces in good light, views, sunsets. Dark, blurry,
    cluttered and accidental ones score low. Newer phones' photos pass far more often than old cameras' (a quarter of a
    recent year's photos are great).
  - The viewer's details show a photo's score under its stars. A video is judged by its thumbnail.
- **One per moment** shows only the best of each series of similar photos taken one after another (a burst, the same
  group posed again, a view taken a few times), so an event still shows several photos of different things. The best is
  the one with the most stars, then the best looking. A number on it says how many the moment has: click it to see them
  all (or right-click › Show the moment, or the viewer's details). Photos join a moment when they're taken within two
  minutes of each other and look almost the same to CLIP; a moment never drifts far from its first photo or lasts more
  than five minutes. Grouped on this PC after photos are compared (Settings says how many); about a third of a phone
  library is another shot of a moment.
- **Utility shots** stay out of the timeline and the map: screenshots, and photos of receipts, documents, screens,
  boxes, tickets, whiteboards, instructions and labels. CLIP finds them on this PC by comparing each photo with
  descriptions of such records and of memories (people, places, moments). Text read in the photo counts toward a
  record, and faces count against one. Mark or unmark one in the viewer's details, by right-clicking it (or a
  selection) › Utility shot in a gallery, or several at once from the selection bar.
- **Folders**, **On this day** (this date in past years), **Favorites** (4★ and up), **Live Photos**, **Albums**
  (drag to reorder; **Share** one with family through OneDrive, see below), **Tags**, **People**, **Map**, **Duplicates**,
  **Blurry photos**.

### Search
- **One search box** in the title bar (Ctrl+E). Best matches come first. That means photos that *look like* what you
  typed ("birthday cake", "dog on the beach") together with photos whose names, folders, tags, people, places,
  cameras, text or speech contain the words.
- **People, places and dates in a search are looked up first.** "megan in germany wearing a coat" finds the photos of
  Megan taken in Germany, then puts them in order by how much they look like "wearing a coat". It shows the closest
  ones, and every one whose name, folder, tags, text or speech has those words. The heading says what it understood
  ("Photos of Megan in Germany, matching “wearing a coat”"). A search that names nothing works as before.
  - **People** by their whole name, or a first name ("Megan" is Megan; with no one called just that, it's everyone
    with that first name). "megan and emily" is photos with both of them; "megan or emily" is photos with either.
  - **Places**: countries ("Germany", "the UK", "USA"), US states and Canadian provinces ("Oregon", "British
    Columbia"), towns ("Cannon Beach", "Spokane, WA", "Paris France", and OneDrive's place names), your places ("at
    home") and folders named after a place ("Germany 2015"). Photos are placed by where they were taken, so a photo
    OneDrive gave no place name is still in its town, state and country. "in paris or rome" and "in paris and rome"
    are both photos from either.
  - A town or place of yours with a one-word name counts only after "in", "at", "near", "around", "from" or "to",
    because so many are everyday words too ("Sunset", "Home"). The same goes for countries like Turkey and Chad. So
    "megan in spokane" is Spokane, but "turkey dinner" is a plain search.
  - **Dates**: "2019", "june 2019", "2015-2018", "between 2015 and 2018", "since 2020", "before 2010".
  - **Videos**: "kenya videos", "videos of megan". Faces aren't found in videos, so "videos of megan" is the videos
    taken within 10 minutes of a photo of Megan, or with "Megan" in their name, folder or speech.
  - Put a word in quotes to search for it as a word, not a name.
  - OpenStreetMap's place names (a park, a restaurant) aren't looked up this way. They tell where a photo was taken
    *from*, not what's in it, so they're searched as words.
  - With **Exact words**, the words left over must be in the photo's name, folder, tags, text or speech.
- **Exact words** narrows the results to direct word matches.
- **Sort** best match / newest / oldest / best looking. When sorted by date, **group** by day, month or year.
- **Recent searches** and suggestions (people, places, tags) as you type. A name you've started after other words is
  finished for you ("megan in ger" → "megan in Germany").
- A new search started from the results keeps your sort, grouping and filters. **Clear search** (or Esc) takes you
  back to where you started.

### Viewer
- **Zoom**, next and previous, **ratings** (1–5; Clear or 0 removes them), tags, albums, copy (or drag the photo
  into another app), copy path, show in Explorer, open in OneDrive.
- **Details**: date, camera, size, location with the **place name** (your place, the park or restaurant, and the
  town). Click the name or the coordinates to open the map there.
- **Faces**: names on hover, face outlines, and a click takes you to that person.
- **Text in photo**: every line of text in the photo, searchable. Search matches are outlined on the photo, and a
  find box helps with long documents.
- **Similar photos**: the photos and videos that look most like this one.
- **Delete** (Del): to the Recycle Bin, a Live Photo's video included.

### Live Photos and video
- **Live Photos and motion photos** play with Space. Their video can come from:
  - a `.MOV` stored next to the photo (older iPhone photos);
  - an MP4 embedded in the file (Pixel and Samsung);
  - OneDrive, for newer iPhone Live Photos whose video is only in the cloud.
- **Step through frames** ( , and . ). **Save a frame** as a photo (S), or save the motion as an MP4.
- **Sharpest frame** finds the clearest frame in a Live Photo's video, for when the still came out blurry.
- **Video transcripts**, made on your PC with Whisper large-v3-turbo on the graphics card:
  - shown beside the video in sentences and paragraphs, with speakers told apart;
  - click a line to jump to it, and the current line is highlighted as it plays;
  - a find box, and every word is searchable.
- **Video editor**: rotate, trim, remove the sound, and save as MP4.

### Editing (photos)
- Rotate, flip, and crop freely or to a fixed shape. **Smart crop** frames faces and the main subject.
- **Light and colour**:
  - exposure, brightness, contrast, saturation, warmth and tint;
  - **Auto** sets levels, white balance and saturation. It only corrects the colour casts it's confident about, so
    lamp-lit rooms lose their orange cast while daylight scenes are left alone.
- **Save as copy**, **overwrite the original** (the old version goes to the Recycle Bin), or keep the edits in the
  gallery only.

### People, places and the map
- **People from OneDrive**: the names you gave and the people OneDrive merged, with face positions and avatars.
- **Who's this?** (People › Who's this?) goes through the people OneDrive found but nobody named, with a few of their
  faces from over the years. The people in the most photos come first: of all time, or of the last year or the last
  3 months, so the people around you now come before those in many old photos. Type a name, or pick someone already
  named to join them. Names and joins go back to OneDrive too, the way OneDrive's own People page sends them: right
  away, or when OneDrive is connected again (Settings shows anything waiting or refused). Or set someone aside, which
  isn't sent to OneDrive:
  - **Set aside**: out of Who's this? and People, with no name kept. They stay out, even when they're in new
    photos, until you right-click them under People › Show › Set aside and look at them again;
  - **Not someone I know**: left out of People.

  **Not this person**: when OneDrive has put a photo with the wrong person, take it off them, or say who it really is
  (**It's actually…**, someone you've named). On a person's page, right-click a photo (or several selected ones), or select them and use **Not this person**; in the
  viewer, right-click their name under People; in Who's this?, right-click one of the faces before naming. It goes to
  OneDrive too, and stays that way when OneDrive is read again. The photo's details list what was taken off, each with
  **It is them after all**.

  **Use as their picture**: the face a person is shown by. On their page, right-click a photo (or select one and use **Use as their
  picture**); or in the viewer, right-click their name under People. It becomes their cover in OneDrive too.

  People › Show has both, to change your mind, and **Not named yet**: everyone still without a name, to scan at a
  glance. People can go in the same order as Who's this? (most photos of all time, of the last year or of the last
  3 months), with each person's recent count under their picture. Right-click anyone on People to name, join or set
  them aside.
- **Place names**:
  - **your places**: a centre and a radius you draw on the map, e.g. "Home" or "Grandma's";
  - OneDrive's place names, and the nearest town from GeoNames' offline list;
  - optionally, **parks, schools, restaurants, cafés, churches, museums, beaches** and more from OpenStreetMap.
  - All of them are searchable ("Manito Park", "restaurant").
- **Map** with clustered photo markers. The photos in view are listed beside it, and clicking a cluster lists just
  those.
- **Approximate locations** for photos without one, often ones someone else shared with the location taken out. They
  take the place of your photo taken nearest in time: within 15 minutes, or within an hour when the photos before and
  after were taken in the same area. Details shows how close it should be ("within about 150 m") and when that photo
  was taken; the map gives them a dashed outline. They count toward your places, place names and search, like any
  location, but are never written to a file (saved copies and exported videos keep only the file's own).
  - Only phones' photos are placed: a phone sets its clock from the network, a camera keeps whatever time it was given
    (a camera model whose photos carry GPS counts as a phone).
  - Photos are lined up by when they were really taken, not by the hour on their clocks, so your family's photo at
    1 pm in Spokane isn't put where you were at 1 pm in Nairobi. Most phones record their clock's time zone. A photo
    is placed from one whose clock was in another zone only if that zone is in effect within 50 km (near a border).
  - When the photos taken within the hour show people in more than one place, only the photo's own camera model's
    located photos are used. If there are none, or they disagree too, it's left without a location.
  - **Not taken there** in Details removes one for good (**Estimate it again** undoes it), or select photos ›
    Map › Remove approximate locations. Settings › Approximate locations turns them all off.
- **Tracks** (Map › Track): where photos were taken, in order, between two dates; optionally only in the part of the
  map in view. Photos taken one after another close together are one stop, numbered on the map and listed with the
  place's name and the time spent there; a line joins them, dashed where only the order is known (a long gap, a
  flight). Click a stop to list its photos. Also from a selection (Map › Show their track on the map) and from the
  viewer (That day on the map).
  - When photos were taken in more than one place at once (you on a trip, your family at home), the track follows one
    group: the phone with the most photos, and every photo that could have been taken in the same place at the same
    time (so everyone's from before and after you were apart). A list switches to the other groups ("Around Spokane, WA · 240 photos · iPhone 15 Pro Max, iPad Pro").
- **Find a place on the map** by name: your places, the parks, schools and restaurants your photos were taken at,
  and towns (GeoNames, biggest first; "Springfield, IL" or "Paris, France" narrows it down), as you type. Anywhere
  else (an address, a landmark) comes from OpenStreetMap, only when you ask.

### Cleaning up
- **Duplicates**: exact copies, and re-saved or resized versions of the same shot. Extra copies go to the Recycle Bin
  after you confirm.
- **Blurry photos**, blurriest first. Turn on *Live* to see the ones whose video may have a sharper frame.
- **Delete** from the gallery (Del, the selection bar, or right-click) or the viewer. When deleting several, the next
  photo is selected, so you can keep weeding.
- **Compress videos** to save space here and in OneDrive. Find them (search, say, "all right" with *Exact words* and
  the videos filter), select them (Ctrl+A for all), then right-click › Compress videos, or *Compress* on the
  selection bar.
  - The dialog shows the size now and about how much it saves (and why any are left as they are), before anything
    starts.
  - Videos become HEVC at up to 1080p and 30 frames a second (60 becomes 30, 4K becomes 1080p), with HDR kept;
    Dolby Vision's extra layer and an iPhone's spatial audio track go. Phone videos of someone talking end up about
    15% of their size; busier scenes less so.
  - Each one is replaced where it is: same name, same folder, same file dates. Before it takes the original's place,
    the copy is checked: the camera's metadata (date, time zone, place, camera, every tag) is copied over byte for
    byte, and it must read back the same. Its transcript, tags, ratings and albums stay with it.
  - Slow-motion videos, Live Photo videos, ones only in OneDrive, and ones that wouldn't save at least 15% are left as
    they are. OneDrive keeps the previous version in its version history for a while.
  - It runs in the background, one video at a time, below normal priority; the status bar shows how far it's got and
    how much it has saved, and *Stop* stops it. Closing the app pauses it until next time. Settings › Video compression
    shows the totals and anything that couldn't be done; the viewer's details say what a video was compressed from.
  - Needs FFmpeg (`winget install Gyan.FFmpeg`).

### OneDrive
- **Sign in** (Settings) to read OneDrive's tags, categories and places, and to open photos on OneDrive.com. This uses
  Microsoft Graph with read-only access.
- **Connect** the OneDrive web session (Settings) to play Live Photo videos stored only in OneDrive, and to bring in
  people, names and faces.
- **Publish to OneDrive** (Settings), so what you add here shows on OneDrive's website and in its app, and to family
  you share an album with there. Each part is off until you turn it on:
  - **captions** on videos, from their transcripts (OneDrive's player shows them under CC). Adding them gives the
    video a new modified time in OneDrive and on your PC; a video whose size hasn't changed keeps its transcript,
    thumbnail and search data;
  - **tags** you add here;
  - **albums** made here, as OneDrive albums, to share from OneDrive;
  - **favorites**: photos with at least the stars you choose.

  **Share** on an album (its page, or right-click it in Albums) puts just that album in OneDrive, even with albums off
  here, then opens it on OneDrive's website, where you choose who can see it. From then on it's kept in step like the
  rest: what you change in it here goes to OneDrive's album, and deleting it here deletes it there (the delete says
  so). Photos that aren't in OneDrive are left out.
  - The album's page and its tile in Albums say where it stands: *Going to OneDrive…*, *In OneDrive*, or what it's
    waiting for (you to sign in to OneDrive again, another open copy, OneDrive itself), and the status bar says when
    it's arrived. Once it's there, **Share in OneDrive** opens it in your browser.
  - When OneDrive's sign-in here has expired, Share says so and takes you to sign in again; the album goes up by itself
    straight after. Settings says so too.

  **Albums made in OneDrive come here**, linked both ways, like an album you shared from here: photos put in or
  taken out, a new name, or deleting it, made on either side, shows on the other. If both renamed it, OneDrive's name
  wins. OneDrive's automatic albums (*Your weekend recap*, single days) stay in OneDrive. A photo in OneDrive's album
  that isn't on this PC stays there, and the album says how many. Changes made in OneDrive come here within a few
  minutes (straight away when you open Albums), through the OneDrive sign-in above, so that goes on even when the web
  session needs signing in again.

  It sends only what changed, one change every couple of seconds, and only ever changes or takes back what it put
  there. Turning a part off leaves what's in OneDrive. An album holds its own copy of each photo, made with the
  captions and tags the photo has then, so a video's captions go up before the album. OneDrive's search doesn't look
  at captions or tags; searching them stays here.
- Files On-Demand placeholders (cloud-only files) are never downloaded just to index them.

### Remote access (another computer on your network)
- **Open the library from another computer** on the same network:
  - the timeline, best-match and exact-word search (sorted and grouped, with suggestions);
  - On this day, Favorites, Live Photos, Videos, People, Tags, Folders, the Map (approximate locations outlined
    dashed, and marked in the details), Albums, Duplicates and Blurry photos;
  - the filters: people, photos or videos, rating, quality, one per moment (the number on a photo shows the moment),
    best looking first, Live Photos only, utility shots;
  - finding a place on the map, as in the app.
- **Organize from there too**:
  - right-click a photo to rate it or clear its stars;
  - select photos, then rate, add to an album, tag, mark as utility shots or delete them (to the main PC's Recycle
    Bin);
  - make, rename and delete albums;
  - Who's this?, and naming, joining and setting aside people (names and joins go to OneDrive through the main PC);
  - clear out duplicates.
- **Edit from there too**:
  - photos: rotate, flip, crop (free or a fixed shape), light and colour, Auto; save as a copy, overwrite the
    original, or keep the edits in the gallery. The main PC renders the previews and the result, with the app's own
    renderer, so it looks the same as editing there.
  - Live Photos and videos: find the sharpest frame, step frame by frame, and save a frame as a photo;
  - videos: trim, turn and remove the sound, saved as an MP4 next to the original.

  Everything but rating needs the main PC's permission (Settings › Remote access › *Let them change things too*).
- **The viewer**:
  - photos at screen size, with zoom;
  - face and text outlines;
  - videos and Live Photos;
  - details: place, people, tags, albums, text in the photo, what's said in a video, with a find box;
  - similar photos, star ratings, and downloading the original.
- **In a browser** (any computer, tablet or phone) at `https://<computer name>:47813`. A computer with Photo Gallery
  and your OneDrive doesn't need this: it has the library itself (see the shared library, below).
- **The main PC does the work**: searching by description on its graphics card, decoding HEIC for browsers,
  fetching Live Photo videos from OneDrive. The other computer needs nothing installed but a browser.
- **Off until you turn it on** (Settings › Remote access, with a passphrase). Other computers can browse, search,
  view, download and rate; changing or editing anything else is a separate switch. OneDrive's sign-in never leaves
  the main PC.
- **Secured for a home network**:
  - it only answers computers on the local network;
  - the connection is encrypted (HTTPS, with a certificate the main PC makes for itself);
  - the passphrase is stored only as a salted PBKDF2 key, and wrong guesses lock the guesser out for longer each time.

  Photo Gallery on the other computer shows the main PC's **security code** the first time, to compare with the one
  in its Settings; after that it only accepts that certificate. Browsers warn once that the connection isn't private,
  because nothing vouches for a certificate the PC made itself.

### Sharing the library between your computers
- **One library on several computers**, such as the main PC, a laptop and the kitchen PC. Each keeps its own copy,
  kept in step through a folder named **`Photo Gallery Database`** in the library's photo folder (for example
  `OneDrive\Pictures\Photo Gallery Database`):
  - ratings, tags, albums, people, places, dates, edits kept in the gallery and search data all reach the other
    computers;
  - a change goes out a few seconds after you stop, then takes as long as OneDrive does to deliver it.
- **Each computer works on its own**, also when it's offline or the others are off, and catches up when OneDrive brings
  their changes.
- **The photos stay in OneDrive, where they are.** A computer shows thumbnails the others made, so it doesn't need
  every photo downloaded. A photo downloads when you open it full size. The folder is never indexed as photos.
- **Settings › Share with my other computers…**, on the computer that has all your photos:
  - it first keeps a copy of the database as it was (`gallery.before-sharing-….db`, in the app's data folder);
  - it then writes a full copy of the library into the folder, about 280 MB for 250,000 photos;
  - in the background, it adds the thumbnails, about 6 GB;
  - OneDrive uploads it all, which takes a while on a home connection (6 GB is about 40 minutes at 20 Mbps up).
- **On each other computer, nothing to set up.** A computer whose photo folder has the `Photo Gallery Database` folder
  in it uses that library:
  - a new computer (the first start, or one with nothing indexed yet) joins by itself, before indexing anything;
  - a computer that already has its own library asks once, *Join the library shared from …?*. Later, **Settings › Use
    the shared library…** does it;
  - that computer's own library is replaced by the shared one (its database is kept, renamed);
  - Settings shows how far it is, also after going elsewhere and back. Indexing and thumbnails wait meanwhile;
  - it takes a few minutes for a big library, more while OneDrive downloads the full copy; then it starts again.
- **One computer is in charge** of the jobs only one should do:
  - removing photos that are gone;
  - OneDrive's people and tags, and publishing;
  - place names, compressing videos, writing changed dates into the files, and estimating dates and locations.

  It has to have every photo downloaded ("Always keep on this device"). Any computer adds new photos and works on the
  ones it has. *Put this computer in charge*, in Settings, hands the job over.
- **People's pictures are shared too:** the computer that makes someone's picture puts it in the folder, and the others
  use it rather than make their own, so every computer shows the same face and none has to download a photo to make
  one. Choosing another photo for someone, or taking the photo it shows off them, has it made again.
- **Built so OneDrive can't mix it up:**
  - each file in the folder has one writer, so OneDrive never has two versions to choose between;
  - each computer adds its changes to one file of its own, in numbered batches. Another computer takes in a batch only
    once all of it has arrived;
  - the computer in charge writes a full copy every week, or sooner once 50 MB of changes have come since the last
    one (what a computer joining reads on top of it); the last four are kept, as restore points;
  - after each full copy, each computer starts a new change file. The old one goes once the copy has it and every other
    computer has taken it in, checked hourly. A computer not heard from in 35 days doesn't hold it back;
  - a thumbnail pack with no thumbnail left in it (all of them made again since), or a pack of people's pictures with
    none left in it, goes too, once every other computer
    has caught up with the one that made it;
  - *Tidy up the shared folder*, in Settings on the computer in charge, writes a full copy now and lets go of what
    nothing needs any more. Settings says how much went, and which computer the rest are waiting for;
  - *Rebuild from the full copy*, in Settings, is for a computer that was away too long.
- **From the earlier layout:** a library shared from `OneDrive\Apps\Photo Gallery\Library` moves into the photo folder
  by itself when the computer in charge starts this version. The other computers follow once OneDrive shows it there,
  and each moves its own change files into the new kind of file.
- **Not yet:**
  - choosing which jobs each computer does;
  - one list of library folders for all the computers (each keeps its own, set from the library's when it joins);
  - people's face pictures on a computer that hasn't downloaded those photos.

### What stays on your PC and what doesn't
- Indexing, thumbnails, transcripts, text recognition, sharpness, similar photos and description search all run
  locally. Nothing is uploaded.
- Downloaded once:
  - the AI models: Whisper about 1.6 GB, CLIP about 860 MB, speaker models about 50 MB;
  - GeoNames' town list, about 10 MB.
- Place names from OpenStreetMap are **off until you turn them on**. When on, they send the rough areas (squares of
  about 5 × 4 km) where your photos were taken to OpenStreetMap's Overpass service, once each.
- The map shows OpenStreetMap tiles.
- Finding a place on the map searches this PC as you type. Only "Search OpenStreetMap for …" sends what you typed to
  OpenStreetMap's Nominatim service, one search at a time.
- Remote access is **off until you turn it on**. When on, it serves your library only to computers on your local
  network that have the passphrase.
- Publishing to OneDrive is **off until you turn it on**. When on, it writes into your own OneDrive what you chose:
  captions (the text of your transcripts), tags, albums and favorites.
- Sharing the library is **off until you turn it on**. When on, the library's data and thumbnails go into the
  `Photo Gallery Database` folder in your photo folder in OneDrive. That's everything the app knows about each photo,
  including people's names and where their faces are. Anyone you share the photo folder with in OneDrive can read it.

## Getting started

### Requirements
- Windows 10 (19041) or later, or Windows 11, x64.
- The [.NET 10 SDK](https://dotnet.microsoft.com/download). To run a build without the SDK, install the .NET 10
  Runtime and the ASP.NET Core 10 Runtime (the web server behind remote access).
- The WebView2 runtime (built into Windows 11). It's used by the map and the OneDrive connection.
- For iPhone and camera formats: *HEIF Image Extensions*, *HEVC Video Extensions* and *Raw Image Extension* from the
  Microsoft Store.
- Optional but recommended: a graphics card with current drivers. Transcripts use Vulkan and similar photos use
  DirectML; without one they run on the CPU, much more slowly.
- Optional: [FFmpeg](https://www.gyan.dev/ffmpeg/builds/) for compressing videos (`winget install Gyan.FFmpeg`).
- Disk space: about 2.5 GB for the AI models, and about 25 KB of thumbnails plus 4 KB of database per photo (for
  250,000 photos: about 6 GB of thumbnails and a 1 GB database).

### Build and run
Double-click **`PhotoGallery.bat`** in the repo root. It builds the app (quick when nothing changed, so it's always
the latest after pulling), then starts it. `PhotoGallery.bat nobuild` starts the last build as it is. It won't start
a second copy of that build, or build while it's running.

### An everyday copy, on all your computers
`PhotoGallery.bat install` builds a Release copy, with .NET included, into your OneDrive at `OneDrive\Apps\Photo
Gallery`, then starts it. Run it again to update; close Photo Gallery first.
- **This computer:** it adds **Photo Gallery** to the Start menu. To pin it to the taskbar, right-click it there ›
  **Pin to taskbar**, once (not the open app's taskbar button, which would skip the updates).
- **Your other computers:** once OneDrive has the folder, double-click `Photo Gallery.exe` in it, once. That adds
  Photo Gallery to their Start menu too. They need nothing else installed. If OneDrive hasn't downloaded all the
  app's files yet, it waits for them, showing how far OneDrive has got; closing that window stops it.
- **Updates arrive by themselves.** Each start checks the folder first and copies only what changed, a few MB for most
  updates. An update waits while Photo Gallery is open on that computer, or while OneDrive is still bringing it.
- **An update that arrives while Photo Gallery is open** is announced in the status bar, once OneDrive has brought all
  of it: *A new version of Photo Gallery is ready. Restart now*. Restart now closes Photo Gallery as closing it by hand
  would, and it opens again on the new version a moment later. Otherwise the update is taken the next time Photo
  Gallery starts. Photo Gallery looks for one a minute after it starts, then every 5 minutes. The other **Restart now**
  buttons, in Settings, take an update that's there too.
- **Which version is running** is at the bottom of Settings, under Library: when it was built and from which commit,
  and whether a newer one is waiting.
- **What it did** is in `launcher.log`, in `%LocalAppData%\PhotoGallery`: each update, and any file OneDrive couldn't
  download.
- **Each computer runs its own copy**, in `%LocalAppData%\Programs\PhotoGallery`, never the one in OneDrive. That way an
  update arriving there can't swap files under a copy that's open.

The copy `PhotoGallery.bat` builds is titled **Photo Gallery (dev)**.

Both use the same library data, so the dev copy is tested on the whole library, and both can be open at once:
- The first one opened does the background work: indexing and watching the folders, OneDrive, transcripts, text in
  photos, sharpness, similar photos, place names and remote access. The other says so in Settings, still does what
  you ask of it on screen (a video's transcript, a photo's text, searches, edits), and takes over within half a
  minute when the first closes. To try background work in the dev copy, close the everyday one.
- Settings changed in one copy reach the other when it restarts; neither undoes the other's changes.
- A dev copy that changes the database (a new version) changes it for both. The everyday copy carries on with what it
  knows; update it to match.

Or from a terminal:

```
dotnet build PhotoGallery.slnx
dotnet run --project src/PhotoGallery.App
```

### First run
1. The library starts as `%OneDrive%\Pictures`. Add or remove folders in **Settings › Library folders**.
2. The first index of about 250,000 files takes a few minutes. Later starts check for changes in about a second, and
   files added or changed while the app runs are picked up automatically.
3. The background work starts about a minute after launch and runs newest first. Progress is shown in Settings:
   - thumbnails;
   - text in photos;
   - sharpness;
   - video transcripts;
   - similar-photo matching.
4. Optional, all in Settings:
   - **Sign in** to OneDrive;
   - **Connect** the web session, for people and cloud Live Photos;
   - turn on **Place names**.

### Remote access
1. On the computer with the library: **Settings › Remote access**. Set a passphrase (a few words work well), then
   turn it on. Settings shows the address and a **security code**. If Windows asks whether Photo Gallery may use the
   network, allow it on **private** networks. The network itself has to be set to *Private* in Windows.
2. On the other computer, open `https://<computer name>:47813` in a browser, accept the warning about the
   certificate, and enter the passphrase.
3. The main PC has to be on and awake, with Photo Gallery running.
4. To test it from another computer (with a Claude Code agent there), follow
   [docs/remote-testing.md](docs/remote-testing.md). `dotnet run --project tools/PhotoGallery.Cli -- remote-check
   <computer>` checks a host from the command line.

### Keyboard
| Where | Keys |
|---|---|
| Anywhere | **Ctrl+E** search · **Alt+←/→** or mouse back/forward buttons: back/forward |
| Gallery | **Enter** open · **Del** delete · **Ctrl+C** copy · **Ctrl+Shift+C** copy paths · **Ctrl+wheel** tile size |
| Viewer | **←/→** previous/next · **Space** play Live Photo/video · **1–5** rate, **0** clear · **E** edit · **I** info · **Del** delete · **Ctrl+C** copy · **Ctrl+Shift+C** copy path · **Ctrl+F** find in transcript or photo text · **Esc** close |
| Viewer, video | **,** / **.** previous/next frame · **S** save frame |
| Photo editor | **[** / **]** rotate · **Ctrl+S** save as copy · **Esc** close |
| Video editor | **Space** play/pause · **I** / **O** set start/end · **Ctrl+S** save · **Esc** close |
| Remote (web) | **/** or **Ctrl+E** search · grid: **Ctrl+A** select all, **Del** delete, **Esc** clear · viewer: **←/→**, **Space** play Live Photo, **1–5** rate, **0** clear, **I** info, **F** faces, **T** text, **+/−** zoom, **E** edit, **,** / **.** frames, **S** save frame, **Del** delete, **Esc** close · editor: **[** / **]** rotate, **Ctrl+S** save as copy |

### Your data
The database, thumbnail and video caches, AI models, settings, `app.log` and videos being compressed (`compress`) live in
`%LocalAppData%\PhotoGallery`.
Deleting that folder resets the app; your photos aren't touched. Caches are never kept inside a OneDrive folder. A
shared library's folder in OneDrive is the exception: it holds the library's data and thumbnails, for the other
computers. `--data <folder>` on the command line starts a copy of the app with another data folder.

## Project layout

| Path | What |
|---|---|
| `src/PhotoGallery.App` | WinUI 3 app (Windows App SDK, unpackaged) |
| `src/PhotoGallery.Core` | Indexing, metadata, SQLite data layer, search, thumbnails, OneDrive clients, places, similarity |
| `src/PhotoGallery.Embedder` | CLIP on the graphics card (DirectML), a separate process so its ONNX Runtime doesn't clash with the others |
| `src/PhotoGallery.Speakers` | Who's speaking in video transcripts (sherpa-onnx), a separate process so its ONNX Runtime doesn't meet Windows' own |
| `src/PhotoGallery.Remote` | Remote access: the HTTPS server (Kestrel) and the web app it serves (`web/`) |
| `src/PhotoGallery.Launcher` | `Photo Gallery.exe` in `OneDrive\Apps\Photo Gallery`: brings each computer's own copy of the app in step with the one there, then starts it (.NET Framework 4.8, so it needs nothing installed) |
| `tests/PhotoGallery.Core.Tests` | xUnit v3 tests (`dotnet test --project tests/PhotoGallery.Core.Tests`) |
| `tools/PhotoGallery.Cli` | Headless indexing, stats, a thumbnail benchmark, a remote access check, and `compress-check` (compresses copies of videos into a folder and runs the same checks, never touching the originals) (`dotnet run --project tools/PhotoGallery.Cli -- stats`) |
| `tools/remote-testing` | The message channel for testing remote access from another computer |
| `tools/Install.ps1` | Installs or updates the everyday copy for all your computers, in OneDrive (`PhotoGallery.bat install`) |
| `tools/icons` | The app icon's SVGs, and `MakeIcons.cs`, which renders the `.ico` and the web icons from them (`dotnet run tools/icons/MakeIcons.cs`) |
| `spikes/` | Early experiments (OneDrive Live Photo video) |
| `docs/plan.md` | Plan, decisions and findings |
| `docs/store-plan.md` | What it would take to publish in the Microsoft Store |
| `docs/remote-testing.md` | How to test remote access from another computer |
| `docs/web-plan.md` | The plan for the family: publish to OneDrive first (built), then Photo Gallery on the web for search (Cloudflare, two logins, backups to OneDrive), maybe an iPhone app |
| `docs/cloud-plan.md` | The plan for sharing the library between computers through a OneDrive folder: each PC keeps its own copy, kept in step by change files and weekly full copies; one computer is in charge (format, timings, phases) |

## Credits

Built with the Windows App SDK (WinUI 3), Win2D, SQLite (Microsoft.Data.Sqlite, Dapper) and MetadataExtractor. Also:

- **Speech**: [Whisper.net](https://github.com/sandrohanea/whisper.net) running OpenAI's Whisper, with Silero VAD.
- **Speakers**: [sherpa-onnx](https://github.com/k2-fsa/sherpa-onnx), with pyannote segmentation and NVIDIA NeMo
  TitaNet.
- **Similar photos and utility shots**: OpenAI [CLIP](https://github.com/openai/CLIP) ViT-L/14, in the ONNX export by Xenova on
  Hugging Face, run with ONNX Runtime and DirectML.
- **Quality**: LAION's [improved aesthetic predictor](https://github.com/christophschuhmann/improved-aesthetic-predictor)
  (sac+logos+ava1-l14-linearMSE, Apache 2.0), its layers multiplied out into one set of weights
  (`tools/photo-quality-weights.py`).
- **Text in photos**: Windows' built-in OCR.
- **Map**: [Leaflet](https://leafletjs.com) and Leaflet.markercluster, with map tiles © OpenStreetMap contributors.
- **Place names**: © [OpenStreetMap](https://www.openstreetmap.org/copyright) contributors (ODbL), through the Overpass
  API. Towns from [GeoNames](https://www.geonames.org) (CC BY 4.0).

Each component and model keeps its own license; see their projects.
