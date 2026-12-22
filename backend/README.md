# m4xmudovv Workshop backend

The Workshop catalog inside m4xmudovv is powered by this small server-side service. It imports the
Telegram channel metadata over **MTProto (Telethon)** — the Bot API cannot read the complete
historical channel archive — caches small preview thumbnails and streams an original wallpaper
file **only when the user selects Download** for that wallpaper.

## Security model

- Telegram credentials (`TELEGRAM_API_ID`, `TELEGRAM_API_HASH`, `TELEGRAM_SESSION`) are read from
  the **backend environment only**. They are never embedded in the Windows/Linux app, never
  returned by the API and never written to logs.
- The service binds to `127.0.0.1:8787` by default. If you expose it remotely, put a TLS reverse
  proxy with authentication in front of it.
- Browsing (`GET /api/workshop`, `GET /api/workshop/{id}` and `GET /api/workshop/{id}/thumbnail`)
  serves paged metadata and small thumbnails only. It never downloads original wallpaper files.
- `GET /api/workshop/{id}/download` is the only endpoint that touches the original document and
  streams it directly to the client without keeping a copy on the server.
- `.env`, session strings, caches and `__pycache__` are ignored by git. Never commit a real
  `TELEGRAM_SESSION` or API hash.

## Setup

Requirements: Python 3.10+ and a Telegram user account that can view the channel
(`https://t.me/m4xmudovvv`, public by default).

```bash
cd backend
python3 -m venv .venv
.venv/bin/pip install -r requirements.txt
```

Create a Telethon session string once (it asks for your phone, the login code and the 2FA password
if enabled):

```bash
.venv/bin/python create_session.py
```

Copy the printed `TELEGRAM_SESSION` value. Export the configuration in your shell or service
manager (never put real values in `.env.example`):

```bash
export TELEGRAM_API_ID=1234567
export TELEGRAM_API_HASH='...'
export TELEGRAM_SESSION='...'
export WORKSHOP_CHANNEL=m4xmudovvv              # optional, default
export WORKSHOP_HOST=127.0.0.1                  # optional, default
export WORKSHOP_PORT=8787                       # optional, default
export WORKSHOP_CACHE_DIR=./cache                # optional, default backend/cache
export WORKSHOP_POLL_SECONDS=300                # optional; 0 disables polling
export WORKSHOP_FULL_SYNC_SECONDS=21600         # optional; 0 disables periodic full syncs
export WORKSHOP_HISTORY_LIMIT=0                 # optional; 0 = import whole available history
```

`TELEGRAM_SESSION_FILE` can point to a protected file containing the session string instead of
passing it in `TELEGRAM_SESSION`.

Run the service:

```bash
.venv/bin/python -m workshop_backend
```

The server starts even without credentials: it serves any cached catalog and generates clear
placeholder thumbnails, and reports the missing variable names in `/api/workshop/status` so the app
can explain what still needs to be configured.

## API

| Method | Path | Purpose |
| --- | --- | --- |
| `GET` | `/health` | Service status |
| `GET` | `/api/workshop/status` | Sync status, configuration state, last error, catalog version |
| `GET` | `/api/workshop?page=0&pageSize=24&q=` | Paged catalog metadata (newest first) |
| `GET` | `/api/workshop/{id}` | One wallpaper's metadata |
| `GET` | `/api/workshop/{id}/thumbnail` | Cached/generated small preview image |
| `GET` | `/api/workshop/{id}/download` | Stream the original document (explicit user action only) |
| `POST` | `/api/workshop/refresh` | Ask the backend to sync new posts now (`?full=true` for a full resync) |

The catalog contains only supported wallpaper formats (PNG/JPEG/BMP/GIF images and
MP4/WebM/WMV/MOV/MKV videos). Telegram uploads sent as documents are recognized by filename
extension and MIME type (including generic `application/binary` uploads with a real image
extension). Stickers, installers and other files are ignored. Video wallpapers posted as a full
original document plus a short preview clip with the same filename are merged into one item; the
larger full-quality document is always the downloadable original.

Thumbnails come from Telegram's `PhotoSize` preview when available (never by downloading the
original). If a post has no preview image the backend generates a branded placeholder card with
the title and format. Cached metadata and thumbnails live under `WORKSHOP_CACHE_DIR`. Deleted
posts disappear on the next full sync, and a download for a deleted post returns `410 Gone` and
removes the entry from the catalog.

## Desktop app configuration

The app contains **no** Telegram credentials. Its default backend URL is
`http://127.0.0.1:8787`; change it in **Settings → Library → Workshop server** (or set
`M4XMUDOVV_WORKSHOP_URL` for a session). The app caches catalog metadata and thumbnails under
`<app data>/workshop`, loads catalog pages lazily, checks for new posts automatically, and adds a
downloaded wallpaper to the normal library so the existing preview/apply/multi-monitor controls
work unchanged.

## Known limitations

- A running backend with a valid MTProto user session is required for fresh data; without it the
  app shows cached data or a clear setup/connection message.
- If the channel is private or restricted, the Telegram account used for `TELEGRAM_SESSION` must
  already be a member of it.
- Thumbnail quality depends on the preview Telegram stores; posts without one get a generated
  placeholder until a preview exists.
- `POST /api/workshop/refresh` only schedules a sync; the catalog updates shortly afterwards.
