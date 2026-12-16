/* The launcher's shared types and fixed tables: the modes on offer, the map
   pool and its server codes. Named demo.ts because it began as stand-in data
   before the backend existed; everything live now comes from the API. */

/* `soon` marks a mode that is shown but cannot be queued for. Kept visible
   rather than hidden so the plan is legible: the mode exists, it is not ready.
   The backend already sizes Wingman matches (Matchmaker.PlayersFor), so this is
   only about not offering a queue nobody can fill yet. */
export type Mode = { id: string; name: string; format: string; note: string; size: number; soon?: boolean };
export type Stats = { matches: number; winRate: number; kd: number; adr: number };
/* What /api/matches returns: one player's view of a match. The map is a
   server code (de_mirage), not a display name.
   "D" is a draw — MR12 without overtime can end 12-12. */
export type MatchRow = {
  id: number; map: string; result: "W" | "L" | "D"; score: string;
  kd: string; adr: number; delta: number; playedAt: string;
};
/* `delta` is the rating change from this player's last finished match, so the
   board shows movement as well as standing. `provisional` marks a rating still
   inside its first ten matches (see docs/RATING.md). */
export type LeaderRow = {
  rank: number; playerId: number; name: string; rating: number;
  wins: number; losses: number; winRate: number; delta: number; provisional: boolean;
};
export type NewsCategory = "patch" | "update" | "event";
export type NewsPost = {
  id: string; category: NewsCategory; title: string; date: string;
  excerpt: string; body: string[];
  badge?: string; // big watermark on the featured card, e.g. a version number
};

export const MODES: Mode[] = [
  { id: "comp",    name: "Competitive", format: "5v5 · MR12", note: "Ranked. Map veto, full match.", size: 5 },
  { id: "wingman", name: "Wingman",     format: "2v2 · MR8",  note: "Ranked. Short matches, small maps.", size: 2, soon: true },
];

export const MAP_POOL = ["Mirage", "Inferno", "Nuke", "Ancient", "Anubis", "Dust II", "Train"];
export const MAP_CODE: Record<string, string> = {
  Mirage: "de_mirage", Inferno: "de_inferno", Nuke: "de_nuke", Ancient: "de_ancient",
  Anubis: "de_anubis", "Dust II": "de_dust2", Train: "de_train",
};

// the other way round: servers and the API talk in codes, screens show names
export const MAP_NAME: Record<string, string> = Object.fromEntries(
  Object.entries(MAP_CODE).map(([name, code]) => [code, name]),
);

export const NEWS_CATEGORIES: [NewsCategory, string][] = [
  ["patch", "Patch notes"],
  ["update", "Updates"],
  ["event", "Events"],
];
