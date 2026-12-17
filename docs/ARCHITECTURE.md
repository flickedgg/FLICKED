# How FLICKED fits together

Four programs and a database. The backend owns every decision; everything else
asks it. This document is the map: what talks to what, in what order, and which
piece is trusted with what.

If a diagram disagrees with the code, the code is right and this file is stale.

---

## 1. The whole system

```mermaid
graph TB
    subgraph players["Players"]
        launcher["<b>Launcher</b><br/>Tauri · Rust + React<br/>queue, friends, history"]
    end

    subgraph admins["Admins"]
        dashboard["<b>Dashboard</b><br/>Next.js<br/>manage the server pool"]
    end

    subgraph public["Anyone"]
        website["<b>Website</b><br/>Next.js<br/>marketing, docs"]
    end

    backend["<b>Backend</b><br/>ASP.NET Core · C#<br/>every rule lives here"]
    db[("<b>PostgreSQL</b><br/>players, matches,<br/>friendships, servers, queue")]

    subgraph games["Community hardware"]
        cs2["<b>CS2 servers</b><br/>Metamod + CounterStrikeSharp<br/>+ MatchZy"]
    end

    steam["<b>Steam</b><br/>OpenID + Web API"]

    launcher -->|"HTTPS · bearer token"| backend
    dashboard -->|"HTTPS · session cookie"| backend
    website -.->|"static, no API calls yet"| backend
    backend --> db
    backend -->|"RCON · TCP 27015"| cs2
    cs2 -->|"match events · HTTPS"| backend
    backend -->|"verify sign-in, read profiles"| steam
    launcher -->|"sign in, in the system browser"| steam
```

**The rule that shapes everything:** the backend decides, the clients display.
No client is trusted with identity, match results, or who may do what.

---

## 2. Inside the backend

```mermaid
graph TB
    subgraph controllers["Controllers · HTTP"]
        auth["AuthController<br/>sign-in, sessions, /me"]
        queue["QueueController<br/>join, accept, vote, leave"]
        friends["FriendsController"]
        party["PartyController<br/>invite, accept, kick, code"]
        social["SocialController<br/>/api/social/state, polled"]
        matches["MatchesController<br/>your history"]
        news["NewsController<br/>LeaderboardController"]
        adminSrv["AdminServersController<br/>the pool, admin only"]
        adminNews["AdminNewsController<br/>the feed, admin only"]
        adminMatch["AdminMatchesController<br/>cancel a match, admin only"]
        srvApi["MatchServerController<br/>ServersController<br/>called by CS2 servers"]
    end

    subgraph services["Services · the rules"]
        currentPlayer["CurrentPlayer<br/>token or cookie → Player"]
        serverAuth["ServerAuth<br/>X-Server-Token → GameServer"]
        steamOpenId["SteamOpenId · SteamProfile"]
        matchmaker["Matchmaker<br/>queue → matches, phases"]
        partySvc["Parties<br/>who may join, leave, invite"]
        socialSvc["Social<br/>party state for a screen"]
        pool["ServerPool<br/>claim · release · sweep"]
        starter["MatchStarter<br/>token + RCON command"]
        newsSvc["NewsPosts<br/>publish · edit · remove"]
        rcon["Rcon<br/>Source RCON client"]
        secrets["Secrets · ServerSecrets<br/>hash what you check,<br/>encrypt what you replay"]
    end

    subgraph loops["Background loops"]
        poolJanitor["PoolJanitor · 30s<br/>expire leases, check servers,<br/>hourly: delete dead sign-ins"]
        mmJanitor["MatchmakerJanitor · 2s<br/>form, advance, start,<br/>sweep expired invites"]
    end

    db[("PostgreSQL · EF Core")]

    auth --> steamOpenId
    auth --> currentPlayer
    queue --> currentPlayer
    friends --> currentPlayer
    party --> currentPlayer
    party --> partySvc
    party --> socialSvc
    social --> currentPlayer
    social --> socialSvc
    queue --> partySvc
    queue --> matchmaker
    matches --> currentPlayer
    adminSrv --> currentPlayer
    adminSrv --> pool
    adminSrv --> starter
    adminSrv --> secrets
    adminNews --> currentPlayer
    adminNews --> newsSvc
    adminMatch --> currentPlayer
    adminMatch --> matchmaker
    news --> newsSvc
    srvApi --> serverAuth
    srvApi --> pool

    mmJanitor --> matchmaker
    mmJanitor --> partySvc
    mmJanitor --> pool
    mmJanitor --> starter
    poolJanitor --> pool
    pool --> rcon
    starter --> rcon
    starter --> secrets

    controllers --> db
    services --> db
    loops --> db
```

Controllers are thin: authenticate, validate, call a service, shape a response.
Anything with a rule in it (who may claim a server, what a fair match is, when a
lease has expired) lives in a service, so the matchmaker and an admin pressing a
button go through exactly the same code.

---

## 3. Signing in

Two clients, two ways to carry a session, one `Sessions` table.

```mermaid
sequenceDiagram
    participant L as Launcher (Rust)
    participant B as Browser
    participant API as Backend
    participant S as Steam

    Note over L: the launcher can hold a secret,<br/>a browser cannot
    L->>L: listen on 127.0.0.1:<free port>
    L->>B: open /auth/steam/login?port=…
    B->>API: GET /auth/steam/login
    API->>B: redirect to Steam
    B->>S: sign in (password never touches FLICKED)
    S->>B: redirect back with an assertion
    B->>API: GET /auth/steam/callback
    API->>S: check_authentication (server to server)
    S-->>API: is_valid:true
    API->>API: find or create Player by Steam ID
    API->>B: redirect to 127.0.0.1:<port>?code=…
    B->>L: the one-time code
    L->>API: POST /auth/exchange { code }
    API-->>L: session token (shown once)
    L->>L: store in the OS keychain
```

**Why a code rather than the token:** URLs end up in browser history and logs.
The code is single-use, expires in two minutes, and the token only ever travels
in a request the launcher makes itself.

**The dashboard** uses the same verification but ends differently: the backend
sets an **HttpOnly cookie** and redirects back, because a browser cannot keep a
token safely. `CurrentPlayer` accepts either.

**Verification is server to server.** Everything arriving from the browser is a
claim; only Steam confirming it makes it true. But Steam confirms an assertion
for *any* site that signs people in with Steam, so before asking, the backend
checks the assertion was issued for its own callback: `return_to` must be this
callback (from `Steam:PublicUrl`) with exactly this request's query, signed by
Steam's endpoint, and recent (see `SteamOpenId.Refuse`).

---

## 4. A match, start to finish

```mermaid
sequenceDiagram
    participant P as 10 launchers
    participant API as Backend
    participant MM as MatchmakerJanitor (2s)
    participant Pool as ServerPool
    participant CS as CS2 server + MatchZy

    P->>API: POST /api/queue
    Note over MM: every 2 seconds
    MM->>MM: FormMatchesAsync<br/>group by rating window
    MM-->>P: match found (polled)
    P->>API: POST /api/queue/accept ×10
    MM->>MM: all accepted → Voting
    P->>API: POST /api/queue/vote ×10
    MM->>MM: most votes wins → Pending

    MM->>Pool: ClaimAsync(mode, matchId)
    Note over Pool: SELECT … FOR UPDATE SKIP LOCKED<br/>so two matches cannot take one server
    Pool-->>MM: a server, now Reserved
    MM->>CS: RCON: matchzy_loadmatch_url <url> X-Match-Token <token>
    CS->>API: GET /api/matches/{id}/config (with that token)
    API-->>CS: roster, map, and where to report
    CS->>API: series_start
    CS->>API: going_live
    API->>Pool: MarkHosting (lease 20m → 90m)
    Note over CS: the match is played
    CS->>API: map_result (score + per-player stats)
    CS->>API: series_end
    API->>Pool: ReleaseAsync → Idle
```

**The config carries its own reporting settings**, so a stock MatchZy needs
nothing configured by hand beyond an RCON password.

**MatchZy never retries and never deduplicates.** So every handler is idempotent,
and the lease is the safety net: a lost `series_end` cannot strand a server, and
the matchmaker cancels the match on the same clock, so it cannot strand ten
players either (§5).

---

## 5. Two state machines

```mermaid
stateDiagram-v2
    direction LR
    [*] --> Accepting: a full match found,<br/>or a short one after 20s
    Accepting --> Voting: everyone accepted
    Accepting --> Cancelled: someone declined or left,<br/>the 20s ran out, or an admin cancelled
    Voting --> Pending: map chosen (15s)
    Pending --> Live: going_live
    Live --> Finished: map_result / series_end
    Voting --> Cancelled: someone left,<br/>or an admin cancelled
    Pending --> Cancelled: no server ready in 2m,<br/>nobody went live in 20m,<br/>someone left, or an admin cancelled
    Live --> Cancelled: no result in 90m,<br/>or an admin cancelled
    Cancelled --> Finished: a late result still counts
    Finished --> [*]
    Cancelled --> [*]
```

Every arrow out of Accepting, Voting, Pending and Live is a conditional `UPDATE …
WHERE Status = <expected>`, the same claim on the row that finishing a match
uses, so a decline and the timeout cannot both happen to one match, a cancel
never lands on a match a result has already finished, and `going_live` never
revives a cancelled one. The cancels a person asks for (leaving, an admin's
cancel) also take the match's `MatchmakerJanitor.Starting` entry first, as the
janitor's own cancels do, and are refused with "try again in a moment" while the
match is being put on a server. Who goes back to the queue depends on why it was
cancelled:

| Cancelled because | Requeued |
|---|---|
| someone declined | every party whose members all accepted, except the decliner's |
| someone left before it went live (`POST /api/queue/leave-match`) | the same as a decline: everyone else whose party all accepted, never the leaver's |
| an admin cancelled it (`POST /api/admin/matches/{id}/cancel`) | nobody: something was wrong with this match, and they can queue themselves |
| the 20s accept window ran out | every party whose members all accepted |
| no server was ready within 2 minutes (`Matchmaker.ServerWindow`) | everyone |
| nobody went live within the 20 minute reserve lease | nobody: they are probably away |
| no result within the 90 minute match lease | nobody, and nobody is rated |

A result that arrives after a Live match was cancelled is still saved and rated:
the cancel was a guess that it had been lost, and a real score proves otherwise.
That holds for an admin's cancel too: the game was played, so it counts. A live
match cannot be left by a player; only an admin can end it early.

```mermaid
stateDiagram-v2
    direction LR
    [*] --> Offline: registered by an admin
    Offline --> Idle: answers RCON (checked every 30s)
    Idle --> Offline: stops answering
    Idle --> Reserved: claimed for a match
    Reserved --> Hosting: going_live
    Hosting --> Idle: series_end
    Reserved --> Idle: lease expired (20m)
    Hosting --> Idle: lease expired (90m)
```

The lease arrows are the ones that matter. Without them, one crashed server
leaves the pool silently and forever.

---

## 6. The data

```mermaid
erDiagram
    Players ||--o{ Sessions : "signs in"
    Players ||--o{ LoginCodes : "one-time"
    Players ||--o| PartyMembers : "is in at most one"
    Parties ||--|{ PartyMembers : "has"
    Parties ||--o{ PartyInvites : "has pending"
    Parties ||--o| QueueEntry : "waits, as one"
    Players ||--o{ MatchPlayers : "plays"
    Players ||--o{ Friendships : "requester / addressee"
    Matches ||--|{ MatchPlayers : "has ten"
    Matches ||--o| Servers : "is hosted on"

    Players {
        int Id PK
        string SteamId UK "null for seeded demo rows"
        string Name "refreshed from Steam"
        int Rating
        bool IsAdmin
    }
    Matches {
        int Id PK
        string Map "chosen by vote"
        int ScoreA_ScoreB
        enum Status "Accepting→Voting→Pending→Live→Finished"
        string ConfigTokenHash "one match only"
    }
    MatchPlayers {
        int MatchId PK_FK
        int PlayerId PK_FK
        int Team "0 or 1"
        int Kills_Deaths_Adr "from map_result"
        datetime AcceptedAt
        string MapVote
    }
    Servers {
        int Id PK
        string Host_Port UK
        string RconPasswordEncrypted "encrypted, not hashed"
        string TokenHash
        enum Status
        datetime LeaseUntil "the safety net"
    }
    QueueEntry {
        int PartyId UK "one queue at a time"
        enum Mode
        datetime JoinedAt "window widens from here"
    }
    Parties {
        int Id PK
        int LeaderId FK "only the leader queues and invites"
        string Code UK "nullable; the leader's party code"
        datetime CreatedAt
    }
    PartyMembers {
        int PartyId FK
        int PlayerId UK "the database enforces one party each"
        datetime JoinedAt "display order, and who leads next"
    }
    PartyInvites {
        int PartyId FK
        int ToPlayerId "unique with PartyId"
        int FromPlayerId
        datetime ExpiresAt "swept by MatchmakerJanitor"
    }
```

**Every queue entry is a party**, and somebody playing alone is a party of one.
There is no second shape of queue entry for solo players, so there is no solo
path for the party path to disagree with: the matchmaker only ever asks how many
seats a row takes and what it is rated.

**Derived, never stored:** a player's rank, win rate, K/D and ADR; a match's
result; whether a server is free. Anything stored twice eventually disagrees
with itself.

---

## 7. Who is trusted with what

| Credential | Held by | Stored as | Proves |
|---|---|---|---|
| Session token | Launcher, in the OS keychain | SHA-256 hash | you are this player |
| Session cookie | Browser, HttpOnly | the same `Sessions` row | you are this admin |
| Server token | A CS2 server's config | SHA-256 hash | this is that server |
| Match token | Sent in the RCON command | SHA-256 hash | this is that one match |
| RCON password | The backend | **encrypted** (Data Protection) | lets FLICKED command a server |

**Hash what you only check; encrypt what you have to replay.** An RCON password
has to be sent again, so it cannot be hashed; everything else is only ever
compared, so it is never stored in a form anyone could use.

**The launcher's webview never sees a token.** Rust holds it, makes the
authenticated calls, and hands the interface names and numbers only, so a
scripting bug in the UI cannot walk off with a session.

---

## 8. Inside the launcher

```mermaid
graph LR
    subgraph webview["Webview · React + TypeScript"]
        views["Views<br/>Play · Matches · Friends<br/>Leaderboard · News"]
        hooks["Hooks<br/>useSession · useSocial<br/>useQueue · useParty · usePresence"]
        api["lib/api.ts<br/>public endpoints"]
    end

    subgraph rust["Rust · src-tauri"]
        authrs["auth.rs<br/>Steam sign-in, keychain"]
        apirs["api.rs<br/>authenticated calls"]
        presence["presence.rs<br/>Discord rich presence"]
    end

    backend["Backend"]

    views --> hooks
    hooks --> api
    hooks -->|"invoke()"| authrs
    hooks -->|"invoke()"| apirs
    api -->|"news, leaderboard"| backend
    apirs -->|"+ bearer token"| backend
    authrs --> backend
```

**The split:** public data (news, leaderboard) is fetched straight from the
webview; anything about *you* goes through Rust, because that is where the token
lives. Each authenticated endpoint gets its own command rather than one general
"call this path", so a compromised webview cannot borrow the token freely.

---

## 9. Inside the dashboard

```mermaid
graph LR
    routes["app/servers · app/news<br/>server components<br/>app/page.tsx redirects to /servers"]
    shell["components/dash-shell.tsx<br/>the admin gate"]
    session["lib/session.ts<br/>forwards the cookie"]
    panels["servers-panel · news-panel<br/>client components"]
    libs["lib/servers.ts · lib/news.ts<br/>credentials: include"]
    backend["Backend<br/>/api/admin/servers<br/>/api/admin/matches<br/>/api/admin/news"]

    routes --> shell --> session --> backend
    routes --> panels --> libs --> backend
```

**The gate is a component, not a layout.** `DashShell` wraps each page rather
than `app/layout.tsx` doing the checking, because the gate has to know which
page was asked for: that is the `returnTo` Steam sends somebody back to, and a
layout cannot return a sign-in card in place of the route beneath it.

**Two gotchas worth knowing**, both of which cost time here:

- A **server component's** fetch does not carry the browser's cookies. They have
  to be read with `next/headers` and forwarded by hand, or every request looks
  signed out.
- A **client component's** fetch needs `credentials: "include"`, and the backend
  must name the dashboard's origin in CORS: a wildcard is refused once
  credentials are involved.

The admin check runs on the server on every request, with no caching, so a
revoked session or a removed admin flag takes effect immediately.

---

## 10. What runs on a timer

| Loop | Every | Does |
|---|---|---|
| `MatchmakerJanitor` | 2s | form matches, advance accept/vote phases, cancel stranded matches, start ready matches |
| `PoolJanitor` | 30s | reclaim expired leases, check each server over RCON |
| `PoolJanitor`, sign-ins | 1h | delete sessions revoked or expired, and login codes used or expired, more than a day ago (`SignInSweep`) |

Both open a fresh DI scope per pass (a `BackgroundService` is a singleton and
must never hold a `DbContext`) and swallow exceptions, because one bad pass must
not end the loop for the life of the process.

The sign-in sweep only deletes rows that can no longer sign anybody in: a session
with `RevokedAt` set or an `ExpiresAt` in the past is refused by `CurrentPlayer`,
and a code that is used or expired is refused by `/auth/exchange`. The day of
grace keeps a sign-in that just failed around long enough to ask why.

---

## Where the seams are

Things deliberately left as boundaries, so they can be replaced without touching
the rest:

- **The pool answers one question:** "give me a server for this match". Today the
  answer comes from a table of registered servers; automatic provisioning would
  be another way a row appears, and matchmaking would never notice.
- **MatchZy sits behind two endpoints** (a config and an event feed). A custom
  CounterStrikeSharp plugin would speak the same two.
- **Presence and the queue are polled today.** SignalR would replace the polling
  without changing what the screens render.
