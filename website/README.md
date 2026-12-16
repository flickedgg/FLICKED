# FLICKED website

The public landing page: what FLICKED is, a preview of the launcher, and how to
self-host it. A single static Next.js page; it makes no calls to the API.

It is also the reference implementation of the design system: the tokens in
`app/globals.css` are the ones everything else FLICKED ships follows.

## Running it

```bash
npm install
npm run dev          # http://localhost:3000
```

| Variable | Default | What it is |
|---|---|---|
| `NEXT_PUBLIC_SITE_URL` | `https://$VERCEL_PROJECT_PRODUCTION_URL` on Vercel, else `http://localhost:3000` | The site's own public address. Link previews (Open Graph, Twitter cards) need absolute URLs, so set this in production. |

`npm run lint` checks the code; `npx next build` builds it.

## Read next

- [docs/DESIGN.md](../docs/DESIGN.md): colours, type, components, and the
  known gaps on the website.
- [docs/ARCHITECTURE.md](../docs/ARCHITECTURE.md): where the website sits in the
  whole system.
