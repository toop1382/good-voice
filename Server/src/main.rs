mod channel;
mod dashboard;
mod network;
mod protocol;
mod room;
mod router;

use clap::Parser;
use tokio::sync::watch;

use crate::dashboard::DashboardState;
use crate::room::{spawn_pruning_task, RoomManager};
use crate::router::PacketRouter;

#[derive(Parser, Debug)]
#[command(name = "goodvoice-server", about = "Low-Latency Voice Chat Server (Rust)")]
struct Args {
    /// UDP port (also supports legacy --port / -p)
    #[arg(long = "udp-port", short = 'p', alias = "port", default_value_t = 50005)]
    udp_port: u16,

    #[arg(long = "tcp-port", default_value_t = 50006)]
    tcp_port: u16,

    #[arg(long = "ws-port", default_value_t = 50007)]
    ws_port: u16,

    #[arg(long = "dashboard-port", default_value_t = 5000)]
    dashboard_port: u16,

    #[arg(long = "no-udp", default_value_t = false)]
    no_udp: bool,

    #[arg(long = "no-tcp", default_value_t = false)]
    no_tcp: bool,

    #[arg(long = "no-ws", default_value_t = false)]
    no_ws: bool,

    #[arg(long = "no-dashboard", default_value_t = false)]
    no_dashboard: bool,

    /// Comma-separated protocols (e.g. "udp,tcp,ws")
    #[arg(long = "protocols", alias = "proto")]
    protocols: Option<String>,

    /// Echo sender's own audio back to themselves (for single-client testing)
    #[arg(long = "echo-self", default_value_t = false)]
    echo_self: bool,
}

#[tokio::main]
async fn main() {
    let args = Args::parse();

    let mut enable_udp = !args.no_udp;
    let mut enable_tcp = !args.no_tcp;
    let mut enable_ws = !args.no_ws;
    let enable_web = !args.no_dashboard;

    if let Some(ref proto) = args.protocols {
        let p = proto.to_lowercase();
        enable_udp = p.contains("udp");
        enable_tcp = p.contains("tcp");
        enable_ws = p.contains("ws") || p.contains("websocket");
    }

    println!("==================================================");
    println!("   LOW-LATENCY VOICE CHAT SERVER (Rust Edition)");
    println!("==================================================");
    if enable_udp {
        println!("  UDP       -> port {}  (low-latency, fire-and-forget)", args.udp_port);
    }
    if enable_tcp {
        println!("  TCP       -> port {}  (reliable, length-prefixed frames)", args.tcp_port);
    }
    if enable_ws {
        println!("  WebSocket -> ws://0.0.0.0:{}/voice/  (browser/WebGL friendly)", args.ws_port);
    }
    if enable_web {
        println!("  Dashboard -> http://localhost:{}/  (web control panel)", args.dashboard_port);
    }
    if args.echo_self {
        println!("  Echo Self -> ENABLED (loopback testing mode)");
    }
    println!("==================================================");

    let room_manager = RoomManager::new();
    room_manager
        .echo_self
        .store(args.echo_self, std::sync::atomic::Ordering::Relaxed);
    let router = PacketRouter::new(room_manager.clone());
    let (shutdown_tx, shutdown_rx) = watch::channel(false);

    let mut handles = Vec::new();

    handles.push(spawn_pruning_task(room_manager.clone(), shutdown_rx.clone()));

    if enable_udp {
        let rm = room_manager.clone();
        let rt = router.clone();
        let sd = shutdown_rx.clone();
        let port = args.udp_port;
        handles.push(tokio::spawn(async move {
            if let Err(e) = network::udp::run_udp_server(port, rm, rt, sd).await {
                eprintln!("[UDP] Fatal error: {}", e);
            }
        }));
    }

    if enable_tcp {
        let rm = room_manager.clone();
        let rt = router.clone();
        let sd = shutdown_rx.clone();
        let port = args.tcp_port;
        handles.push(tokio::spawn(async move {
            if let Err(e) = network::tcp::run_tcp_server(port, rm, rt, sd).await {
                eprintln!("[TCP] Fatal error: {}", e);
            }
        }));
    }

    if enable_ws {
        let rm = room_manager.clone();
        let rt = router.clone();
        let sd = shutdown_rx.clone();
        let port = args.ws_port;
        handles.push(tokio::spawn(async move {
            if let Err(e) = network::ws::run_ws_server(port, rm, rt, sd).await {
                eprintln!("[WS] Fatal error: {}", e);
            }
        }));
    }

    if enable_web {
        let state = DashboardState {
            room_manager: room_manager.clone(),
            udp_enabled: enable_udp,
            tcp_enabled: enable_tcp,
            ws_enabled: enable_ws,
        };
        let sd = shutdown_rx.clone();
        let port = args.dashboard_port;
        handles.push(tokio::spawn(async move {
            if let Err(e) = dashboard::run_dashboard(port, state, sd).await {
                eprintln!("[Web] Failed to start dashboard: {}", e);
            }
        }));
    }

    println!("\nServer running. Press CTRL+C to stop.\n");
    let _ = tokio::signal::ctrl_c().await;
    println!("\nShutting down...");
    let _ = shutdown_tx.send(true);

    for h in handles {
        let _ = tokio::time::timeout(std::time::Duration::from_secs(2), h).await;
    }
    println!("Shutdown complete.");
}
