# FLICKED dashboard

The admin side of FLICKED: the server pool (add, edit and remove CS2 servers,
cancel a running match) and the news feed the launcher shows. Next.js, signed
in with Steam through the backend, and only open to the SteamID64s listed in the
API's `FLICKED_ADMIN_STEAM_IDS`.

## Running it

Start the API first (see the root [README](../README.md)), then:

```bash
npm install
npm run dev          # http://localhost:3000
```

The API expects the dashboard on `http://localhost:3000` by default (for CORS
and the sign-in redirect); set `Dashboard:Url` on the API if you run it
elsewhere.

| Variable | Default | What it is |
|---|---|---|
| `NEXT_PUBLIC_API_URL` | `http://localhost:5165` | Where the API lives. Baked into the build, so set it **before** `next build`, not when starting the server. |

`npm run lint` checks the code; `npx next build` produces a standalone server
in `.next/standalone` that runs with Node alone.

## Read next

- [docs/ARCHITECTURE.md §9](../docs/ARCHITECTURE.md#9-inside-the-dashboard): how
  the admin gate works, and the two cookie gotchas that cost time here.
- [docs/DEPLOY.md](../docs/DEPLOY.md#the-dashboard): building and hosting it. It
  has to run on the same host as the API, because its session cookie is
  `SameSite=Lax`.
- [docs/DESIGN.md](../docs/DESIGN.md): the design system it follows.
