# Noctis for Android — Play Console answers

Copy these into Play Console → your app. Section names are the Console's as of
September 2026; if a label moved, the question text is what to match. Facts behind each
answer were verified against the Android build (see docs/superpowers/plans/phase4-parts/
part-a-release.md, Task A5); the Noctis-account answers against the account design
(docs/superpowers/specs/2026-09-28-android-account-sync-design.md). The app now makes two
online lookups, album descriptions from Last.fm and artist photos from Deezer (October 2026):
see "Data safety" below. Re-check that section if another one is added.

## Create app

| Field | Answer |
|---|---|
| App name | Noctis |
| Default language | English (United States) – en-US |
| App or game | App |
| Free or paid | Free (this cannot be changed to paid later) |
| Declarations | Tick Developer Program Policies and US export laws |

## Store settings

| Field | Answer |
|---|---|
| App category | Music & Audio |
| Tags | Music player, Lyrics (pick the closest the Console offers) |
| Contact email | the address you want shown publicly on the listing |
| Website | https://noctisapp.cc |

## Main store listing

| Field | Source |
|---|---|
| App name | `listing/en-US/title.txt` |
| Short description | `listing/en-US/short-description.txt` |
| Full description | `listing/en-US/full-description.txt` |
| App icon | `icon-512.png` |
| Feature graphic | `feature-graphic.png` |
| Phone screenshots | `screenshots/*.png` (2–8; upload in file-name order) |

## App content

**Privacy policy:** `https://noctisapp.cc/privacy/android`

**Ads:** No, my app does not contain ads.

**App access:** All functionality is available without any special access. The one sign-in
(Settings → Account) is optional and links the phone to the user's own Noctis desktop app on
their computer; there is no account on any developer server to give the reviewer. If the
form offers an instructions box, paste: "Noctis plays audio files already on the device. Tap
Add folder and pick any folder that contains music files. Settings → Account optionally
connects to the Noctis desktop app the user runs on their own computer (local network); the
rest of the app works without it. Album pages show a description fetched from Last.fm, and
artist pages a biography fetched from Wikipedia (found through MusicBrainz) and a photo fetched from Deezer."

**Content rating** (IARC questionnaire). Email: your contact email. Category: the one for
utility / productivity / communication / other apps (Noctis is not a game, not social,
not a store or streaming service). Answer **No** to every content question:

- Violence, blood, gore: No
- Sexuality, nudity: No
- Profanity or crude humour: No (the app shows no content of its own; lyrics come from
  the user's own files)
- Controlled substances (drugs, alcohol, tobacco): No
- Gambling or simulated gambling: No
- User interaction: users cannot communicate with each other, share content, or share
  their location: No to all
- Digital purchases: No
- Unrestricted internet / web browser: No

Expected result: rated for everyone (e.g. ESRB Everyone, PEGI 3).

**Target audience and content:** Target age group **18 and over** only. Appeals to
children: No. (Selecting any under-13 group puts the app under the Families policy.)

**News app:** No.

**Data safety:**

- Does your app collect or share any of the required user data types? **No.**
  - Why this is true: nothing reaches the developer or any third party. The app has no
    analytics, crash reporting or ads SDK and no developer server, and keeps the library
    index, settings, favourites, playlists, play history and queue in app-private storage.
    Its only network connection is optional and user-initiated: after the user signs in
    under Settings → Account, it talks to the Noctis desktop app on the user's own computer
    at the address the user typed, over TLS pinned to a certificate fingerprint the user
    confirmed. It sends the account name and password once to get a per-device key (the
    password is never stored), then the device key, a random install id, the phone's model
    name, library requests and the user's own favourites, ratings, playlist edits and plays;
    it streams and downloads the user's own music back. The developer never receives any of
    it. No log file is written automatically; Settings → Export logs saves one (with keys and
    passwords masked) only where the user chooses. Android's own device backup (allowBackup)
    is the user's backup to their Google account, not data the developer receives; the
    account link and downloads are kept in no-backup storage.
  - Owner's call: Google defines collection as data leaving the device and has no explicit
    exemption for a server the user runs themselves; "No" rests on the developer receiving
    nothing, as self-hosted clients commonly answer. If a reviewer disagrees, declare instead:
    collected, not shared, processed not ephemerally, required only for the optional account
    feature — Personal info → User IDs (the account name, device id), App activity → App
    interactions and Other user-generated content (plays, favourites, ratings, playlists);
    encrypted in transit: Yes; users can request deletion: Yes (Sign out, or remove the
    device in the desktop's Settings → Account & Devices).
- **Last.fm album descriptions (since October 2026).** Opening an album page sends an HTTPS
  GET to Last.fm's public API (ws.audioscrobbler.com, method album.getinfo) with only the
  album's artist and title and the app's API key; no account, device id or install id. The
  answer is cached in app-private storage. Last.fm, a third party, sees the request and the
  device's IP address. (Verified in code: Noctis.Core LastFmAlbumDescriptions,
  FetchForExactNameAsync; the phone creates it in AndroidApp.axaml.cs.)
  - Owner's call — UNVERIFIED against the Console's current wording, check its definitions
    before answering. The artist and title are public catalogue facts about music, not
    information about the user, so "No" may still hold. But they reveal which albums the user
    opens, and Google counts data sent to a third party from the app as shared. The safer
    declaration, if in doubt: App activity → App interactions — collected: Yes, shared: Yes
    (with Last.fm, to show album descriptions), processed ephemerally: No (Last.fm's own
    policy governs its logs), required: Yes (no switch to turn the lookup off today),
    purpose: App functionality, encrypted in transit: Yes, deletion: not applicable (nothing
    is stored by the developer; Last.fm's policy covers its logs).
  - If you want "No" to stay clearly true, a Settings switch to turn the lookup off (or make
    it opt-in) would make it optional; not built yet.
- **Artist biographies (MusicBrainz, Wikidata, Wikipedia; since December 2026, Last.fm before).**
  Opening an artist page sends HTTPS GETs with only the artist's name to MusicBrainz
  (musicbrainz.org/ws/2/artist search, then a lookup by the id it returned), to Wikidata
  (www.wikidata.org) when MusicBrainz sheds load or to resolve the article, and to Wikipedia's
  REST summary (en.wikipedia.org/api/rest_v1/page/summary); cached a week in app-private storage
  (artist_info/). Same declaration as the album descriptions above, with MusicBrainz and the
  Wikimedia Foundation as the third parties. Last.fm's artist.getinfo answered the app's key with
  error 33 (Pro Required), so no biography ever showed. (Verified in code: Noctis.Core
  ArtistInfoService, the desktop's; the phone creates ArtistInfoBiographySource in
  AndroidApp.axaml.cs.)
- **Deezer artist photos (since October 2026).** Opening an artist page, or artists coming
  into view in the Artists list, Search results or the pinned items, sends an HTTPS GET to
  Deezer's public API (api.deezer.com/search/artist) with only the artist's name (then its
  first-named artist when the full credit finds nothing), and downloads the chosen photo from
  Deezer's image server (cdn-images.dzcdn.net); when several Deezer artists share the name it
  also asks api.deezer.com/artist/<Deezer id>/top for up to three of them and compares their
  song titles with the library on the phone (the titles are never sent). No account, API key,
  device id or install id. The photo is cached in app-private storage (artist_images), and a
  name Deezer did not know is not asked again for three days. Deezer, a third party, sees the
  requests and the device's IP address. (Verified in code: Noctis.Core DeezerArtistPhotos,
  FindAsync and DownloadImageAsync; the phone's DeezerArtistPhotoSource, created in
  AndroidApp.axaml.cs; the lookups start only from the artist page, the Artists grid's
  realised rows, Search's artist results and the pinned artists.)
  - Owner's call — UNVERIFIED against the Console's current wording, the same reasoning as
    Last.fm: an artist's name is a public catalogue fact, not information about the user, so
    "No" may still hold; but it reveals which artists the user looks at, and data sent to a
    third party from the app counts as shared. The safer declaration, if in doubt: App
    activity → App interactions — collected: Yes, shared: Yes (with Deezer, to show artist
    photos), processed ephemerally: No (Deezer's own policy governs its logs), required: Yes
    (no switch to turn the lookup off today), purpose: App functionality, encrypted in
    transit: Yes, deletion: not applicable (nothing is stored by the developer; Deezer's
    policy, https://www.deezer.com/legal/personal-datas, covers its logs).
  - A Settings switch for online artwork and descriptions (or making them opt-in) would make
    "No" clearly true; not built yet.
- **Also in the app and in the privacy policy, not answered above (added 12-14, the same
  reasoning and the same "safer declaration" as Last.fm and Deezer):** Apple Music for animated
  covers (itunes.apple.com; album title and artist; only while Animated Covers is on), LRCLIB for
  lyrics (lrclib.net; the song's details; only for a song with no lyrics of its own), and
  MusicBrainz, fanart.tv and TheAudioDB for artist logos (the artist's name).
- **Scrobbling (Last.fm, ListenBrainz), only after the user connects one.** The plays (song,
  artist, album, time) and the user's session key go to the service the user connected. This is
  the user's listening history sent to a third party under their account, so it is the weakest
  point of a plain "No". Play does not count a transfer the user started and expects as
  "sharing", but it is still data leaving the device. Recommended for the public launch: answer
  **Yes** and declare App activity → App interactions: collected, optional, purpose App
  functionality, encrypted in transit: Yes; deletion: Disconnect in Settings and the service's
  own account page. A declaration that says more than needed is never rejected; one that says
  less than the privacy policy can be.
- With "No", the Console skips the data-type questions. If it asks about encryption in
  transit or deletion requests, those apply only to collected data: none (or, if you
  declare the Last.fm or Deezer lookups, as listed above).

**Government apps:** No. **Financial features:** My app doesn't provide any financial
features. **Health:** My app does not have any health features.

**Advertising ID:** No, my app does not use advertising ID. (The manifest has no
`com.google.android.gms.permission.AD_ID`.)

**Foreground service permissions:**

- Type: **Media playback** (`FOREGROUND_SERVICE_MEDIA_PLAYBACK`).
- Use case: Media playback.
- Description: "Noctis is a music player. Its androidx.media3 MediaSessionService runs as
  a mediaPlayback foreground service while the user is playing music they started, so
  playback continues when they leave the app or turn the screen off, with the standard
  media notification and lock-screen controls. After the user pauses, Media3 keeps it in
  the foreground for up to 10 minutes so playback can be resumed from the notification,
  then the service stops."
- Impact if deferred or interrupted: "The music the user is listening to would stop as
  soon as they switched apps or turned the screen off, which breaks the app's core
  function."
- Video link: upload `artifacts/android/fgs-demo.mp4` to YouTube as **Unlisted** (or Google
  Drive, "anyone with the link") and paste the link.

Second type, since beta 6 (background downloads):

- Type: **Data sync** (`FOREGROUND_SERVICE_DATA_SYNC`).
- Use case: Network transfer: upload or download (wording may differ; pick the download one).
- Description: "Users can download songs from their own computer running the Noctis desktop app
  (over their home network) to keep them on the phone for offline listening. On Android 8-13 a
  dataSync foreground service runs only while downloads the user started are in progress, with
  a progress notification, so they finish when the user leaves the app; it stops as soon as the
  downloads end. On Android 14 and later the app uses a user-initiated data transfer job
  instead."
- Impact if deferred or interrupted: "The downloads the user asked for would stop as soon as
  they left the app, leaving songs half-downloaded until they reopened it."
- Video link: a short screen recording on the phone: start an album download from the album
  page, press Home, pull down the notification shade to show the "Downloading" progress
  notification, then open the app again to show the album's songs downloaded. Upload as
  **Unlisted** like the first video.

**Music and audio permission (`READ_MEDIA_AUDIO`, and `READ_EXTERNAL_STORAGE` with
maxSdkVersion 32 for Android 8-12):** requested at runtime only when the user turns on
Settings → Music Folders → Find All Music Automatically (or Find All Music on the first-run
card), to list the device's songs through MediaStore.Audio for a music player's library: the
app's core function. Play's Photo and Video Permissions policy (declaration form) covers
READ_MEDIA_IMAGES / READ_MEDIA_VIDEO only; there is no audio declaration form (re-check the
Console's App content page after uploading the build). Data safety stays **No data
collected**: the songs are read on the device and nothing from them leaves it.

**Photo and video permissions / Full-screen intent / Exact alarms:** not used; the Console
only shows these forms when the manifest declares them.
