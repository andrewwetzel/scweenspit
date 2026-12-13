# Orchestra feed specification

ScweenSpit can poll one or more read-only HTTP `orchestra.json` feeds published by an automation
orchestrator on your local network or private VPN. The feature is **off by default** with no feed
URLs configured; turn it on and enter your feed URLs under **Settings ▸ Orchestrator**.

## What the bar shows

- **One chunk per active repo:** the first four letters of the repo name, optional elapsed running
  time, and live child counts by tool (`◆ exam 3:12:05  ● 3  ● 1`).
- A feed that does not report per-run repos gets a single chunk titled `Orch` (or the server's
  short name when multiple feeds are configured).
- A child tool with something waiting on a person gets an amber ring, and the strip pulses when
  the waiting count rises from zero.
- A feed that has never answered is retried every 30 seconds and draws nothing. An answering feed
  is polled at the configured interval (default 5 seconds) and dimmed after 30 seconds if it stops
  answering.
- **Needs cards and list:** items listed under `needs` appear as compact cards above the taskbar
  by the clock (and/or a badged taskbar button, configurable under **Show what needs you**), with
  optional Windows notifications once per need ID.

## Feed endpoint (`GET`)

Example URL: `http://192.0.2.10:8787/orchestra.json`

Response (`application/json`):

```json
{
  "schema": 1,
  "server": "server-a",
  "generated_at": "2026-10-26T10:30:00Z",
  "active": true,
  "orchestrator": { "started_at": "2026-10-26T00:51:23Z" },
  "children": {
    "claude": { "running": 2, "waiting": 1, "idle": 0 },
    "agy":    { "running": 1, "waiting": 0, "idle": 0 }
  },
  "caps": { "claude": 5, "agy": 3, "all": 4 },
  "runs": [
    {
      "run": "run-1",
      "repo": "example-repo",
      "base": "release/v1.0",
      "started_at": "2026-10-26T00:51:23Z",
      "children": {
        "claude": { "running": 2, "waiting": 0, "idle": 1 },
        "agy":    { "running": 1, "waiting": 0, "idle": 0 }
      }
    }
  ],
  "needs": [
    {
      "id": "1a2b3c4d",
      "kind": "approve",
      "title": "Approve merging PR #42 into release/v1.0",
      "detail": "Deployment approval requested",
      "url": "https://deploy.example.com/#approval/1a2b3c4d",
      "command": null,
      "repo": "example-repo",
      "run": "run-1",
      "task": null,
      "created_at": "2026-10-26T13:50:00Z",
      "blocking": true,
      "done_at": null
    }
  ]
}
```

### Field notes

- `schema`: must be `1`. Feeds reporting another schema version are ignored rather than misread.
  Unknown fields are ignored and missing counts default to zero.
- `active`: `false` hides the status strip (items in `needs` still show on their own cards).
  When `orchestrator.started_at` is omitted on an active feed, the earliest run's `started_at` is
  used.
- Elapsed time is computed as `(generated_at - started_at)` on the server's clock plus local
  monotonic elapsed time since the response arrived, so client and server clocks need not match.
- `runs[].repo`: trimmed to the bare repository name (`owner/example-repo.git` → `example-repo`)
  and abbreviated to four letters on the strip. Multiple runs in the same repo are summed together
  and timed from the earliest one.
- `children`: open-ended map of tool name to `{ running, waiting, idle }`. `claude`, `agy`, and
  `agy-ide` are drawn first in their accent colours; any other key is drawn after them in a neutral
  colour and named in the tooltip.

## Needs actions

Items in `needs` represent actions the orchestrator cannot finish on its own.

- `kind`: `approve`, `merge`, `login`, `manual`, or `answer` (any other value is displayed as-is).
- `url` and `command` are optional; only absolute `http://` or `https://` URLs get an **Open** /
  **Approve →** button, and the URL is always read from the latest poll at click time.
- `done_at`: when non-null, ScweenSpit shows the item as *Done, waiting for the orchestrator to
  confirm* until the feed drops it.
- **Mark done:** `POST needs/<id>/done` relative to the feed URL (e.g.
  `http://192.0.2.10:8787/needs/<id>/done`) with an empty body. `204` indicates success; `404`
  indicates the need is already closed.

### Interactive questions (`choices`)

A need may include a `choices` array (or `question` fields) so the user can answer directly from
the card or list:

- Each choice is either `{"id": "...", "label": "...", "description": "..."}` or a plain string
  used as both ID and label.
- `"multi": true` renders checkboxes instead of single-click buttons.
- `"allow_text": true` adds a free-text reply box.
- Submitting sends `POST needs/<id>/answer` with `{"choices": ["<id>", ...], "text": "..." | null}`.
  Any `2xx` response marks the need done locally until the feed updates.

### Passkey approvals (`approve_api`)

An `approve` need with `"approve_api": true` adds an **Approve with passkey** button backed by
Windows WebAuthn (Windows Hello PIN, biometrics, security key, or QR-linked phone), while keeping
**Open page** available as a browser fallback:

1. `POST needs/<id>/approve/options` with body `{}` returns the WebAuthn assertion challenge and
   relying-party metadata:
   ```json
   {
     "session": "...",
     "origin": "https://deploy.example.com",
     "publicKey": {
       "challenge": "<b64url>",
       "rpId": "deploy.example.com",
       "allowCredentials": [{ "id": "<b64url>", "type": "public-key" }],
       "userVerification": "required",
       "timeout": 120000
     }
   }
   ```
2. ScweenSpit requests a platform WebAuthn signature for `origin` and sends
   `POST needs/<id>/approve` with:
   ```json
   {
     "session": "...",
     "credential": {
       "id": "...",
       "rawId": "...",
       "type": "public-key",
       "response": {
         "clientDataJSON": "...",
         "authenticatorData": "...",
         "signature": "...",
         "userHandle": "..."
       },
       "clientExtensionResults": {}
     }
   }
   ```
   A `2xx` response marks the approval complete; error responses may return `{"error": "..."}` to
   display on the card.

Both endpoints live beside the feed URL on the orchestrator's server, which proxies the signed
assertion to the approval verifier. Windows offers passkeys registered with Windows Hello,
hardware security keys, or paired phones (not passkeys stored solely in a browser password manager).
