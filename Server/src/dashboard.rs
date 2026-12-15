use std::net::{Ipv4Addr, SocketAddr, SocketAddrV4};
use std::sync::atomic::Ordering;
use std::sync::Arc;
use axum::extract::{Path, State};
use axum::response::{Html, IntoResponse, Json};
use axum::routing::{get, post};
use axum::Router;
use serde::Serialize;
use tokio::sync::watch;

use crate::protocol::now_unix_ms;
use crate::room::RoomManager;

#[derive(Clone)]
pub struct DashboardState {
    pub room_manager: Arc<RoomManager>,
    pub udp_enabled: bool,
    pub tcp_enabled: bool,
    pub ws_enabled: bool,
}

#[derive(Serialize)]
struct SessionDto {
    client_id: i32,
    endpoint: String,
    protocol: String,
    room_id: i32,
    metadata: String,
    last_active_ms_ago: i64,
}

#[derive(Serialize)]
struct RoomClientDto {
    client_id: i32,
    protocol: String,
}

#[derive(Serialize)]
struct RoomDto {
    room_id: i32,
    client_count: usize,
    clients: Vec<RoomClientDto>,
}

#[derive(Serialize)]
struct StatsResponse {
    active_rooms: usize,
    connected_clients: usize,
    active_speakers: usize,
    echo_self: bool,
    protocols: ProtocolsDto,
    sessions: Vec<SessionDto>,
    rooms: Vec<RoomDto>,
}

#[derive(Serialize)]
struct ProtocolsDto {
    udp: bool,
    tcp: bool,
    ws: bool,
}

async fn index_html() -> Html<&'static str> {
    Html(DASHBOARD_HTML)
}

async fn api_stats(State(state): State<DashboardState>) -> Json<StatsResponse> {
    let now = now_unix_ms();

    let mut sessions: Vec<SessionDto> = state
        .room_manager
        .sessions
        .iter()
        .map(|entry| {
            let s = entry.value();
            let last_ms = s.last_activity_ms.load(Ordering::Acquire);
            SessionDto {
                client_id: s.client_id,
                endpoint: s.get_endpoint().to_string(),
                protocol: s.get_channel().protocol().to_string(),
                room_id: s.room_id.load(Ordering::Acquire),
                metadata: s.get_metadata(),
                last_active_ms_ago: (now - last_ms).max(0),
            }
        })
        .collect();
    sessions.sort_by_key(|s| s.client_id);

    let active_speakers = sessions.iter().filter(|s| s.room_id != 0).count();

    let mut rooms: Vec<RoomDto> = state
        .room_manager
        .rooms
        .iter()
        .map(|entry| {
            let r = entry.value();
            let mut clients: Vec<RoomClientDto> = r
                .clients
                .iter()
                .map(|c| RoomClientDto {
                    client_id: c.value().client_id,
                    protocol: c.value().get_channel().protocol().to_string(),
                })
                .collect();
            clients.sort_by_key(|c| c.client_id);
            RoomDto {
                room_id: r.room_id,
                client_count: clients.len(),
                clients,
            }
        })
        .collect();
    rooms.sort_by_key(|r| r.room_id);

    Json(StatsResponse {
        active_rooms: rooms.len(),
        connected_clients: sessions.len(),
        active_speakers,
        echo_self: state.room_manager.echo_self.load(Ordering::Relaxed),
        protocols: ProtocolsDto {
            udp: state.udp_enabled,
            tcp: state.tcp_enabled,
            ws: state.ws_enabled,
        },
        sessions,
        rooms,
    })
}

async fn api_kick(
    State(state): State<DashboardState>,
    Path(client_id): Path<i32>,
) -> impl IntoResponse {
    state.room_manager.unregister_if_channel(client_id, None);
    Json(serde_json::json!({ "ok": true }))
}

async fn api_join(
    State(state): State<DashboardState>,
    Path((client_id, room_id)): Path<(i32, i32)>,
) -> impl IntoResponse {
    if let Some(session) = state.room_manager.get_session(client_id) {
        let (ok, room_opt) = state.room_manager.join_room(client_id, room_id);
        if ok {
            if let Some(room) = room_opt {
                room.send_existing_users_to(&session);
                room.broadcast_user_joined(&session);
            }
        }
        return Json(serde_json::json!({ "ok": ok }));
    }
    Json(serde_json::json!({ "ok": false }))
}

async fn api_toggle_echo(State(state): State<DashboardState>) -> impl IntoResponse {
    let prev = state.room_manager.echo_self.fetch_xor(true, Ordering::Relaxed);
    Json(serde_json::json!({ "echo_self": !prev }))
}

pub async fn run_dashboard(
    port: u16,
    state: DashboardState,
    mut shutdown: watch::Receiver<bool>,
) -> std::io::Result<()> {
    let app = Router::new()
        .route("/", get(index_html))
        .route("/api/stats", get(api_stats))
        .route("/api/echo-self", post(api_toggle_echo))
        .route("/api/kick/:client_id", post(api_kick))
        .route("/api/join/:client_id/:room_id", post(api_join))
        .with_state(state);

    let addr = SocketAddr::V4(SocketAddrV4::new(Ipv4Addr::UNSPECIFIED, port));
    let listener = tokio::net::TcpListener::bind(addr).await?;
    println!("[Web] Dashboard listening on http://0.0.0.0:{}/", port);

    axum::serve(listener, app)
        .with_graceful_shutdown(async move {
            let _ = shutdown.changed().await;
        })
        .await
}

const DASHBOARD_HTML: &str = r#"<!DOCTYPE html>
<html lang="en">
<head>
<meta charset="UTF-8" />
<meta name="viewport" content="width=device-width, initial-scale=1.0" />
<title>GoodVoice Rust Server Dashboard</title>
<style>
  :root { color-scheme: dark; }
  body { margin:0; font-family: system-ui, -apple-system, Segoe UI, Roboto, sans-serif; background:#080a10; color:#e5e7eb; }
  .wrap { max-width:1360px; margin:0 auto; padding:2rem 1.5rem; display:flex; flex-direction:column; gap:1.5rem; }
  header { display:flex; justify-content:space-between; align-items:center; border-bottom:1px solid #1f2538; padding-bottom:1rem; flex-wrap:wrap; gap:1rem; }
  .dot { width:9px; height:9px; border-radius:50%; background:#10b981; display:inline-block; box-shadow:0 0 8px #10b981; margin-right:6px; }
  .status { font-size:.75rem; font-weight:700; color:#10b981; letter-spacing:.05em; }
  h1 { margin:.25rem 0 0; font-size:1.75rem; }
  .protos { display:flex; gap:.5rem; }
  .tag { font-size:.75rem; font-weight:600; padding:.35rem .7rem; border-radius:6px; background:#121522; border:1px solid #202538; }
  .tag.on { color:#34d399; border-color:rgba(16,185,129,.35); }
  .tag.off { color:#6b7280; }
  .grid { display:grid; grid-template-columns:repeat(auto-fit, minmax(220px, 1fr)); gap:1rem; }
  .card { background:#121522; border:1px solid #1f2538; border-radius:12px; padding:1.25rem; }
  .label { font-size:.8rem; color:#9ca3af; }
  .val { font-size:1.75rem; font-weight:700; margin-top:.25rem; }
  .main { display:grid; grid-template-columns:2.2fr 1fr; gap:1.25rem; align-items:start; }
  @media (max-width:1024px){ .main { grid-template-columns:1fr; } }
  .panel { background:#121522; border:1px solid #1f2538; border-radius:12px; padding:1.25rem; }
  .panel-head { display:flex; justify-content:space-between; align-items:center; margin-bottom:1rem; gap:.75rem; flex-wrap:wrap; }
  input { background:#080a10; border:1px solid #1f2538; color:#f3f4f6; padding:.45rem .75rem; border-radius:8px; outline:none; }
  table { width:100%; border-collapse:collapse; font-size:.875rem; }
  th { text-align:left; color:#9ca3af; padding:.65rem; border-bottom:1px solid #1f2538; }
  td { padding:.75rem .65rem; border-bottom:1px solid #1f2538; }
  .badge { font-size:.72rem; font-weight:700; padding:.2rem .45rem; border-radius:6px; text-transform:uppercase; }
  .udp { background:rgba(99,102,241,.18); color:#818cf8; }
  .tcp { background:rgba(16,185,129,.18); color:#34d399; }
  .websocket { background:rgba(236,72,153,.18); color:#f472b6; }
  .btn { padding:.35rem .65rem; border-radius:6px; border:none; cursor:pointer; font-size:.75rem; font-weight:600; }
  .kick { background:rgba(239,68,68,.18); color:#f87171; }
  .join { background:rgba(34,197,94,.18); color:#22c55e; }
  .room-card { background:#080a10; border:1px solid #1f2538; border-radius:8px; padding:.85rem; margin-bottom:.75rem; }
</style>
</head>
<body>
<div class="wrap">
  <header>
    <div>
      <div class="status"><span class="dot"></span>RUST SERVER ONLINE</div>
      <h1>GoodVoice Server Dashboard</h1>
    </div>
    <div style="display:flex;align-items:center;gap:.75rem;flex-wrap:wrap;">
      <button id="echo-btn" class="btn" onclick="toggleEcho()" style="background:#1f2538;color:#e5e7eb;padding:.45rem .8rem;">Echo Self: OFF</button>
      <div class="protos" id="protos"></div>
    </div>
  </header>
  <div class="grid">
    <div class="card"><div class="label">Active Rooms</div><div class="val" id="m-rooms">0</div></div>
    <div class="card"><div class="label">Connected Clients</div><div class="val" id="m-clients">0</div></div>
    <div class="card"><div class="label">Active Voice Channels</div><div class="val" id="m-speakers">0</div></div>
  </div>
  <div class="main">
    <div class="panel">
      <div class="panel-head">
        <h2 style="margin:0;font-size:1.1rem;">Active Client Sessions</h2>
        <input id="search" placeholder="Search Client ID or Endpoint..." />
      </div>
      <div style="overflow-x:auto;">
        <table>
          <thead><tr><th>Client ID</th><th>Endpoint</th><th>Protocol</th><th>Room</th><th>Metadata</th><th>Last Active</th><th>Actions</th></tr></thead>
          <tbody id="sessions-body"></tbody>
        </table>
      </div>
    </div>
    <div class="panel">
      <h2 style="margin:0 0 1rem;font-size:1.1rem;">Active Rooms</h2>
      <div id="rooms-list"></div>
    </div>
  </div>
</div>
<script>
const qEl = document.getElementById('search');
function fmtAgo(ms){ const s = Math.floor(ms/1000); if(s<2) return 'Just now'; if(s<60) return s+'s ago'; return Math.floor(s/60)+'m ago'; }
async function toggleEcho(){ await fetch('/api/echo-self',{method:'POST'}); refresh(); }
async function kick(id){ await fetch('/api/kick/'+id,{method:'POST'}); refresh(); }
async function joinRoom(id,r){ await fetch('/api/join/'+id+'/'+r,{method:'POST'}); refresh(); }
async function refresh(){
  try{
    const res = await fetch('/api/stats');
    const d = await res.json();
    const echoBtn = document.getElementById('echo-btn');
    echoBtn.textContent = 'Echo Self: ' + (d.echo_self ? 'ON' : 'OFF');
    echoBtn.style.background = d.echo_self ? 'rgba(16,185,129,.22)' : '#1f2538';
    echoBtn.style.color = d.echo_self ? '#34d399' : '#9ca3af';
    document.getElementById('m-rooms').textContent = d.active_rooms;
    document.getElementById('m-clients').textContent = d.connected_clients;
    document.getElementById('m-speakers').textContent = d.active_speakers;
    document.getElementById('protos').innerHTML =
      `<span class="tag ${d.protocols.udp?'on':'off'}">UDP: ${d.protocols.udp?'Running':'Off'}</span>`+
      `<span class="tag ${d.protocols.tcp?'on':'off'}">TCP: ${d.protocols.tcp?'Running':'Off'}</span>`+
      `<span class="tag ${d.protocols.ws?'on':'off'}">WS: ${d.protocols.ws?'Running':'Off'}</span>`;
    const q = qEl.value.trim().toLowerCase();
    const list = d.sessions.filter(s => !q || String(s.client_id).includes(q) || s.endpoint.toLowerCase().includes(q));
    document.getElementById('sessions-body').innerHTML = list.length===0
      ? '<tr><td colspan="7" style="text-align:center;color:#6b7280;padding:2rem;">No active sessions found.</td></tr>'
      : list.map(s => `<tr>
          <td style="color:#a855f7;font-weight:600;">#${s.client_id}</td>
          <td style="font-family:monospace;color:#9ca3af;">${s.endpoint}</td>
          <td><span class="badge ${s.protocol.toLowerCase()}">${s.protocol}</span></td>
          <td>${s.room_id===0?'Lobby (0)':'Room '+s.room_id}</td>
          <td style="color:#9ca3af;">${s.metadata||'-'}</td>
          <td style="color:#9ca3af;">${fmtAgo(s.last_active_ms_ago)}</td>
          <td><button class="btn kick" onclick="kick(${s.client_id})">Kick</button> <button class="btn join" onclick="joinRoom(${s.client_id},1)">Join 1</button></td>
        </tr>`).join('');
    document.getElementById('rooms-list').innerHTML = d.rooms.length===0
      ? '<div style="color:#6b7280;text-align:center;padding:2rem;">No rooms currently active.</div>'
      : d.rooms.map(r => `<div class="room-card">
          <div style="display:flex;justify-content:space-between;margin-bottom:.5rem;">
            <strong style="color:#22d3ee;">Room #${r.room_id}</strong>
            <span style="color:#9ca3af;font-size:.8rem;">${r.client_count} users</span>
          </div>
          ${r.clients.map(c=>`<div style="font-size:.82rem;">• Client #${c.client_id} (${c.protocol})</div>`).join('')}
        </div>`).join('');
  }catch(e){}
}
qEl.addEventListener('input', refresh);
refresh();
setInterval(refresh, 1000);
</script>
</body>
</html>
"#;
