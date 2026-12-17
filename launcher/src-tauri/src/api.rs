//! Every call the launcher makes to the API.
//!
//! The webview never calls the API itself (its CSP `connect-src` allows only IPC):
//! it invokes a command here. Calls tied to *you* carry the session token, which
//! lives in the OS keychain and is never handed to JavaScript; the public ones
//! (news, leaderboard) come through here too, so there is one way to reach the
//! backend instead of two that fail differently.
//!
//! Each endpoint gets its own command rather than one general "call this path"
//! command. A general one would let any script in the webview borrow the token for
//! any request, which is exactly what keeping it in Rust is meant to prevent.

use reqwest::{Method, StatusCode, Url};
use serde_json::Value;

use crate::auth::{read_token, API};

/// One authenticated request.
///
/// `Ok(None)` means "not signed in", which covers both having no token and the
/// server rejecting the one we have. `Err` carries a message worth showing: the
/// API answers a refused action with plain text ("You are already friends."),
/// so that text is passed through rather than replaced with a status code.
async fn send(method: Method, url: Url) -> Result<Option<Value>, String> {
    let Some(token) = read_token() else {
        return Ok(None);
    };

    let response = reqwest::Client::new()
        .request(method, url)
        .bearer_auth(&token)
        .send()
        .await
        .map_err(|e| format!("Could not reach the server: {e}"))?;

    read_reply(response).await
}

/// Ok(None) for "not signed in", Err with the server's own words when it refused.
async fn read_reply(response: reqwest::Response) -> Result<Option<Value>, String> {
    if response.status() == StatusCode::UNAUTHORIZED {
        return Ok(None);
    }

    if !response.status().is_success() {
        let status = response.status();
        let body = response.text().await.unwrap_or_default();
        return Err(if body.trim().is_empty() {
            format!("Request failed ({status}).")
        } else {
            body
        });
    }

    // 204 No Content has no body, so an empty reply is success, not a parse error.
    let body = response.text().await.map_err(|e| e.to_string())?;
    if body.trim().is_empty() {
        return Ok(Some(Value::Null));
    }
    serde_json::from_str(&body).map(Some).map_err(|e| e.to_string())
}

async fn get(path: &str) -> Result<Option<Value>, String> {
    send(Method::GET, url(path)?).await
}

/* News and the leaderboard: the same as any other endpoint, minus the token.

   These used to be fetched by the webview directly, which put them under two
   browser rules the rest of the launcher never meets. Tauri serves the app from
   https://tauri.localhost on Windows, so a plain-http API is mixed content and
   the request is dropped before it is sent; and being a different origin, what
   does get sent needs CORS. Neither applies here, because this is not a browser.

   No token is attached. These endpoints are public, and a request that does not
   carry the session token cannot leak it. */
async fn public_get(path: &str) -> Result<Value, String> {
    let response = reqwest::Client::new()
        .get(url(path)?)
        .send()
        .await
        .map_err(|e| format!("Could not reach the server: {e}"))?;

    if !response.status().is_success() {
        return Err(format!("Request failed ({}).", response.status()));
    }

    response
        .json()
        .await
        .map_err(|e| format!("The server sent something unreadable: {e}"))
}

/// The news posts shown on the front page.
#[tauri::command]
pub async fn news() -> Result<Value, String> {
    public_get("/api/news").await
}

/// The public leaderboard.
#[tauri::command]
pub async fn leaderboard() -> Result<Value, String> {
    public_get("/api/leaderboard").await
}

/// Same as send(), with a JSON body.
async fn send_json(method: Method, url: Url, body: Value) -> Result<Option<Value>, String> {
    let Some(token) = read_token() else {
        return Ok(None);
    };

    let response = reqwest::Client::new()
        .request(method, url)
        .bearer_auth(&token)
        .json(&body)
        .send()
        .await
        .map_err(|e| format!("Could not reach the server: {e}"))?;

    read_reply(response).await
}

/// `API` plus a path we wrote ourselves, so parsing can only fail if that
/// constant is wrong, which would be a bug rather than bad input.
fn url(path: &str) -> Result<Url, String> {
    Url::parse(&format!("{API}{path}")).map_err(|e| e.to_string())
}

/* Ids come from the webview, so they are checked before going into a URL.
   Nothing here can reach another host (the base is fixed), but a negative or
   zero id is never valid and is better refused early than sent. */
fn id_url(prefix: &str, id: i64, suffix: &str) -> Result<Url, String> {
    if id <= 0 {
        return Err("Unknown player.".into());
    }
    url(&format!("{prefix}{id}{suffix}"))
}

/// The signed-in player's own match history.
#[tauri::command]
pub async fn my_matches() -> Result<Option<Value>, String> {
    get("/api/matches").await
}

/* The side of the Play screen, whole, polled: friends, requests, your party and
   the invites waiting for you.

   One request rather than one per list, because they are drawn together and
   fetching them at different instants is how a panel disagrees with itself.

   Takes the ETag from the last answer and hands it back to the server, which
   replies 304 with no body when nothing has changed. That is the usual case, so
   the usual poll costs a request and no parsing, no IPC payload and no re-render
   in the webview.

   Three outcomes, kept distinct because the caller does something different for
   each: `Ok(None)` is "not signed in" as everywhere else in this file,
   `{"unchanged": true}` is 304, and anything else is a new state carrying the
   ETag to send next time. */
#[tauri::command]
pub async fn social_state(etag: Option<String>) -> Result<Option<Value>, String> {
    let Some(token) = read_token() else {
        return Ok(None);
    };

    let mut request = reqwest::Client::new()
        .get(url("/api/social/state")?)
        .bearer_auth(&token);

    // Only a value the server itself gave us is ever sent back.
    if let Some(tag) = etag.filter(|t| !t.is_empty()) {
        request = request.header(reqwest::header::IF_NONE_MATCH, tag);
    }

    let response = request
        .send()
        .await
        .map_err(|e| format!("Could not reach the server: {e}"))?;

    if response.status() == StatusCode::NOT_MODIFIED {
        return Ok(Some(serde_json::json!({ "unchanged": true })));
    }

    let tag = response
        .headers()
        .get(reqwest::header::ETAG)
        .and_then(|v| v.to_str().ok())
        .map(str::to_owned);

    let Some(mut state) = read_reply(response).await? else {
        return Ok(None);
    };

    if let (Some(object), Some(tag)) = (state.as_object_mut(), tag) {
        object.insert("etag".into(), Value::String(tag));
    }

    Ok(Some(state))
}

/// Find a player by name or Steam ID. Each result carries your relationship to
/// them, so the interface knows whether to offer Add, Accept or nothing.
#[tauri::command]
pub async fn search_players(query: String) -> Result<Option<Value>, String> {
    let target = Url::parse_with_params(
        &format!("{API}/api/friends/search"),
        &[("q", query.as_str())],
    )
    .map_err(|e| e.to_string())?;
    send(Method::GET, target).await
}

#[tauri::command]
pub async fn add_friend(player_id: i64) -> Result<Option<Value>, String> {
    send(Method::POST, id_url("/api/friends/requests/", player_id, "")?).await
}

#[tauri::command]
pub async fn accept_friend(player_id: i64) -> Result<Option<Value>, String> {
    send(Method::POST, id_url("/api/friends/requests/", player_id, "/accept")?).await
}

/// Declines a request sent to you, or cancels one you sent: the same row either way.
#[tauri::command]
pub async fn remove_friend_request(player_id: i64) -> Result<Option<Value>, String> {
    send(Method::DELETE, id_url("/api/friends/requests/", player_id, "")?).await
}

#[tauri::command]
pub async fn remove_friend(player_id: i64) -> Result<Option<Value>, String> {
    send(Method::DELETE, id_url("/api/friends/", player_id, "")?).await
}

/* Parties.

   Nothing here decides anything: the backend checks that you lead the party,
   that the person you are inviting is a friend, and that there is room, whatever
   the launcher believes. These commands exist so the webview can ask without
   ever holding the token. */

/// Ask a friend to join your party, making one if you are not in one.
#[tauri::command]
pub async fn party_invite(player_id: i64) -> Result<Option<Value>, String> {
    send(Method::POST, id_url("/api/party/invite/", player_id, "")?).await
}

#[tauri::command]
pub async fn party_accept_invite(party_id: i64) -> Result<Option<Value>, String> {
    send(Method::POST, id_url("/api/party/invites/", party_id, "/accept")?).await
}

/// Turn down an invite sent to you.
#[tauri::command]
pub async fn party_decline_invite(party_id: i64) -> Result<Option<Value>, String> {
    send(Method::DELETE, id_url("/api/party/invites/", party_id, "")?).await
}

/// Take back an invite your party sent, which only its leader may do.
#[tauri::command]
pub async fn party_cancel_invite(party_id: i64, player_id: i64) -> Result<Option<Value>, String> {
    if player_id <= 0 {
        return Err("Unknown player.".into());
    }

    let mut target = id_url("/api/party/invites/", party_id, "")?;
    target
        .query_pairs_mut()
        .append_pair("playerId", &player_id.to_string());

    send(Method::DELETE, target).await
}

/// Leave the party, if it is you; remove somebody from it, if you lead.
#[tauri::command]
pub async fn party_remove_member(player_id: i64) -> Result<Option<Value>, String> {
    send(Method::DELETE, id_url("/api/party/members/", player_id, "")?).await
}

/// The party code, made if there is none yet. Leader only; a solo player gets a
/// party of one to hold it.
#[tauri::command]
pub async fn party_code() -> Result<Option<Value>, String> {
    send(Method::POST, url("/api/party/code")?).await
}

/// A new party code. The old one stops working.
#[tauri::command]
pub async fn party_regenerate_code() -> Result<Option<Value>, String> {
    send(Method::POST, url("/api/party/code/regenerate")?).await
}

/* Join whoever's party has this code.

   The code is typed by a person and goes into a URL path, so it is held to the
   server's own alphabet first: six characters, no 0/O/1/I/L. That keeps a slash
   or a stray `..` out of the path, and turns a typo into an answer without a
   round trip. Lowercase is fine; codes are read aloud. */
#[tauri::command]
pub async fn party_join_code(code: String) -> Result<Option<Value>, String> {
    const ALPHABET: &str = "ABCDEFGHJKMNPQRSTUVWXYZ23456789";

    let code = code.trim().to_ascii_uppercase();
    if code.len() != 6 || !code.chars().all(|c| ALPHABET.contains(c)) {
        return Err("That is not a party code.".into());
    }

    send(Method::POST, url(&format!("/api/party/join/{code}"))?).await
}

/* Matchmaking.

   Every one of these is about the signed-in player, so they go through here
   rather than the webview: the backend works out who is queueing from the token,
   and the interface cannot queue, accept or vote on anybody else's behalf. */

/// Where this player is: idle, searching, found, vote, connecting or live.
#[tauri::command]
pub async fn queue_state() -> Result<Option<Value>, String> {
    get("/api/queue").await
}

#[tauri::command]
pub async fn queue_join(mode: String) -> Result<Option<Value>, String> {
    send_json(Method::POST, url("/api/queue")?, serde_json::json!({ "mode": mode })).await
}

#[tauri::command]
pub async fn queue_leave() -> Result<Option<Value>, String> {
    send(Method::DELETE, url("/api/queue")?).await
}

#[tauri::command]
pub async fn queue_accept() -> Result<Option<Value>, String> {
    send(Method::POST, url("/api/queue/accept")?).await
}

#[tauri::command]
pub async fn queue_decline() -> Result<Option<Value>, String> {
    send(Method::POST, url("/api/queue/decline")?).await
}

/// Leave a match before it is live, which cancels it for everyone.
#[tauri::command]
pub async fn queue_leave_match() -> Result<Option<Value>, String> {
    send(Method::POST, url("/api/queue/leave-match")?).await
}

#[tauri::command]
pub async fn queue_vote(map: String) -> Result<Option<Value>, String> {
    send_json(Method::POST, url("/api/queue/vote")?, serde_json::json!({ "map": map })).await
}

/* Joining the match server.

   Steam's own URL scheme, which is how every CS2 community server is joined:
   steam://connect/host:port, or with the server's game password appended. Steam
   hands it to CS2 if it is already running, and starts it if it is not.

   The address comes from the backend, but is checked here anyway: it ends up in
   a URL handed to the operating system, and "it came from our own API" is a
   weaker guarantee than looking. */
#[tauri::command]
pub async fn connect_to_match(
    app: tauri::AppHandle,
    address: String,
    password: Option<String>,
) -> Result<(), String> {
    use tauri_plugin_opener::OpenerExt;

    let (host, port) = address.split_once(':').ok_or("That server address is malformed.")?;

    let host_ok = !host.is_empty()
        && host.len() <= 253
        && host.chars().all(|c| c.is_ascii_alphanumeric() || c == '.' || c == '-');
    let port_ok = port.parse::<u16>().map(|p| p > 0).unwrap_or(false);
    if !host_ok || !port_ok {
        return Err("That server address is malformed.".into());
    }

    let url = match password.as_deref() {
        // a password with a slash or space in it would break the URL
        Some(p) if !p.is_empty() && p.chars().all(|c| c.is_ascii_graphic() && c != '/') =>
            format!("steam://connect/{address}/{p}"),
        _ => format!("steam://connect/{address}"),
    };

    app.opener()
        .open_url(url, None::<&str>)
        .map_err(|e| format!("Could not hand the server to Steam: {e}"))
}
