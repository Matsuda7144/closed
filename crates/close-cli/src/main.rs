//! `close` プロトコル v1 ヘッドレス PoC 用 CLI（`publish` / `relay` / `view`）。

use std::time::Duration;

use anyhow::Result;
use clap::{Parser, Subcommand};
use close_node::{
    NodeConfig, NodeEvent, PrivacyMode, PublisherNode, RelaySetting, SubscriberNode, now_unix_us,
};
use close_protocol::{
    ChannelSigner, CodecConfig, FLAG_KEYFRAME, InviteTicket, MediaObject, TrackKind,
};
use tokio::io::{AsyncBufReadExt, BufReader};

#[derive(Debug, Parser)]
#[command(name = "close-cli", about = "close プロトコル v1 ヘッドレス実証 CLI")]
struct Cli {
    #[command(subcommand)]
    command: Commands,
}

#[derive(Debug, Subcommand)]
enum Commands {
    /// 合成映像 GOP + 音声を配信し、招待チケットを発行する
    Publish {
        #[arg(long, default_value = "close-poc-stream")]
        title: String,
        #[arg(long, default_value_t = 30)]
        fps: u32,
        #[arg(long, default_value_t = 30)]
        gop: u32,
        #[arg(long, default_value_t = 8192)]
        frame_bytes: usize,
        #[arg(long, default_value_t = 4)]
        max_children: usize,
        #[arg(long, default_value = "Publisher")]
        name: String,
        #[arg(long)]
        relay_only: bool,
        #[arg(long)]
        relay_url: Option<String>,
        #[arg(long)]
        local_only: bool,
    },
    /// チャンネルへ接続して下流ピアへ中継する
    Relay {
        #[arg(long)]
        ticket: String,
        #[arg(long, default_value_t = 4)]
        max_children: usize,
        #[arg(long, default_value = "Relay")]
        name: String,
        #[arg(long)]
        relay_only: bool,
        #[arg(long)]
        relay_url: Option<String>,
        #[arg(long)]
        local_only: bool,
    },
    /// チャンネルを視聴し、署名検証済み GOP と遅延・チャットを表示する
    View {
        #[arg(long)]
        ticket: String,
        #[arg(long, default_value = "Viewer")]
        name: String,
        #[arg(long)]
        relay_only: bool,
        #[arg(long)]
        relay_url: Option<String>,
        #[arg(long)]
        local_only: bool,
    },
}

fn build_config(
    max_children: usize,
    relay_only: bool,
    relay_url: Option<String>,
    local_only: bool,
) -> NodeConfig {
    let relay = if local_only {
        RelaySetting::Disabled
    } else if let Some(url) = relay_url {
        RelaySetting::Custom(url)
    } else {
        RelaySetting::DefaultN0
    };
    NodeConfig {
        privacy: if relay_only {
            PrivacyMode::RelayOnly
        } else {
            PrivacyMode::Standard
        },
        relay,
        max_children,
        ..NodeConfig::default()
    }
}

#[tokio::main]
async fn main() -> Result<()> {
    tracing_subscriber::fmt()
        .with_env_filter(
            tracing_subscriber::EnvFilter::try_from_default_env()
                .unwrap_or_else(|_| tracing_subscriber::EnvFilter::new("info")),
        )
        .init();

    let cli = Cli::parse();

    match cli.command {
        Commands::Publish {
            title,
            fps,
            gop,
            frame_bytes,
            max_children,
            name,
            relay_only,
            relay_url,
            local_only,
        } => {
            let config = build_config(max_children, relay_only, relay_url, local_only);
            let signer = ChannelSigner::generate();
            let configs = vec![
                CodecConfig {
                    track_id: 1,
                    kind: TrackKind::Video,
                    codec_id: "av01".into(),
                    config_version: 1,
                    config_bytes: b"POC_AV1_CFG".to_vec(),
                    width: Some(1920),
                    height: Some(1080),
                    sample_rate: None,
                    channels: None,
                },
                CodecConfig {
                    track_id: 2,
                    kind: TrackKind::Audio,
                    codec_id: "opus".into(),
                    config_version: 1,
                    config_bytes: b"OpusHead".to_vec(),
                    width: None,
                    height: None,
                    sample_rate: Some(48_000),
                    channels: Some(2),
                },
            ];

            let handle = PublisherNode::start(config.clone(), signer, title, configs).await?;
            println!("=== close Publisher 起動 ===");
            println!("ChannelId  : {}", handle.channel_id());
            println!("EndpointId : {}", handle.peer_id());
            println!(
                "Privacy    : {:?} (advertised_ip={})",
                config.privacy,
                handle.has_advertised_ip_addrs()
            );
            println!("Ticket URI : {}", handle.invite_uri()?);
            println!("標準入力に 1 行入力するとチャット送信します。Ctrl+C で終了。");

            let mut events = handle.subscribe_events();
            let event_task = tokio::spawn(async move {
                while let Ok(ev) = events.recv().await {
                    if let NodeEvent::Chat(msg) = ev {
                        println!("[CHAT #{} {}] {}", msg.chat_seq, msg.sender_name, msg.text);
                    }
                }
            });

            let gop_interval =
                Duration::from_secs_f64((gop.max(1) as f64) / (fps.max(1) as f64));
            let mut ticker = tokio::time::interval(gop_interval);
            let mut lines = BufReader::new(tokio::io::stdin()).lines();
            let mut pts_us: i64 = 0;

            loop {
                tokio::select! {
                    _ = tokio::signal::ctrl_c() => {
                        println!("\n終了しています...");
                        break;
                    }
                    _ = ticker.tick() => {
                        let objects: Vec<MediaObject> = (0..gop.max(1))
                            .map(|i| {
                                let frame_dur = 1_000_000i64 / (fps.max(1) as i64);
                                let obj = MediaObject {
                                    object_seq: i,
                                    pts_us,
                                    dts_us: pts_us,
                                    flags: if i == 0 { FLAG_KEYFRAME } else { 0 },
                                    payload: vec![(i & 0xFF) as u8; frame_bytes],
                                };
                                pts_us += frame_dur;
                                obj
                            })
                            .collect();
                        let g = handle.publish_group(1, TrackKind::Video, 1, objects).await?;
                        let st = handle.stats().await;
                        let child_paths = handle.child_paths().await;
                        let direct_children = child_paths
                            .iter()
                            .filter(|(_, p)| p.selected == close_node::TransportKind::Direct)
                            .count();
                        let relay_children = child_paths
                            .iter()
                            .filter(|(_, p)| p.selected == close_node::TransportKind::Relay)
                            .count();
                        println!(
                            "[TX GOP #{}] objects={} children={} (direct={} relay={}) dropped={} reset={}",
                            g.header.group_seq,
                            g.objects.len(),
                            st.child_count,
                            direct_children,
                            relay_children,
                            st.groups_dropped_backpressure,
                            st.groups_reset_expired
                        );
                    }
                    line = lines.next_line() => {
                        if let Ok(Some(text)) = line {
                            if let Err(e) = handle.post_chat(&name, text).await {
                                eprintln!("チャット送信エラー: {e}");
                            }
                        }
                    }
                }
            }

            event_task.abort();
            handle.shutdown().await;
        }
        Commands::Relay {
            ticket,
            max_children,
            name,
            relay_only,
            relay_url,
            local_only,
        } => {
            run_subscriber(
                "Relay",
                &ticket,
                build_config(max_children, relay_only, relay_url, local_only),
                name,
            )
            .await?;
        }
        Commands::View {
            ticket,
            name,
            relay_only,
            relay_url,
            local_only,
        } => {
            run_subscriber(
                "Viewer",
                &ticket,
                build_config(0, relay_only, relay_url, local_only),
                name,
            )
            .await?;
        }
    }

    Ok(())
}

async fn run_subscriber(role: &str, ticket_uri: &str, config: NodeConfig, name: String) -> Result<()> {
    let ticket = InviteTicket::from_uri(ticket_uri)?;
    let handle = SubscriberNode::connect(config, ticket, None).await?;
    println!("=== close {role} 起動 ===");
    println!("ChannelId  : {}", handle.channel_id());
    println!("EndpointId : {}", handle.peer_id());
    println!("標準入力に 1 行入力するとチャット送信します。Ctrl+C で終了。");

    let mut events = handle.subscribe_events();
    let event_task = tokio::spawn(async move {
        while let Ok(ev) = events.recv().await {
            match ev {
                NodeEvent::Connected {
                    parent,
                    depth,
                    title,
                    ..
                } => {
                    println!("[CONNECTED] title='{title}' parent={} depth={depth}", parent.short());
                }
                NodeEvent::MediaGroup(group) => {
                    let latency_ms = (now_unix_us().saturating_sub(group.header.created_at_us)) as f64 / 1000.0;
                    println!(
                        "[RX {:?} #{}] objects={} net_latency={latency_ms:.1}ms (送出→受信, 署名検証OK)",
                        group.header.kind,
                        group.header.group_seq,
                        group.objects.len()
                    );
                }
                NodeEvent::Chat(msg) => {
                    println!("[CHAT #{} {}] {}", msg.chat_seq, msg.sender_name, msg.text);
                }
                NodeEvent::Redirected { to } => {
                    println!("[REDIRECT] -> {}", to.short());
                }
                NodeEvent::FailoverStarted { reason } => {
                    println!("[FAILOVER] {reason}");
                }
                NodeEvent::SecurityViolation { peer, reason } => {
                    println!("[SECURITY] peer={} reason={reason}", peer.short());
                }
                NodeEvent::UpstreamClosed { reason } => {
                    println!("[CLOSED] {reason}");
                }
                NodeEvent::PathUpdated(path) => {
                    let rtt = path
                        .rtt_ms
                        .map(|ms| format!("{ms}ms"))
                        .unwrap_or_else(|| "n/a".into());
                    println!(
                        "[PATH] selected={:?} ip_path={} relay_path={} rtt={rtt}",
                        path.selected, path.has_ip_path, path.has_relay_path
                    );
                }
                NodeEvent::ConfigsUpdated(configs) => {
                    let ids: Vec<&str> = configs.iter().map(|c| c.codec_id.as_str()).collect();
                    println!("[CODECS] updated={ids:?}");
                }
                NodeEvent::PeerHintsUpdated(_) => {}
            }
        }
    });

    let mut lines = BufReader::new(tokio::io::stdin()).lines();
    loop {
        tokio::select! {
            _ = tokio::signal::ctrl_c() => {
                println!("\n終了しています...");
                break;
            }
            line = lines.next_line() => {
                if let Ok(Some(text)) = line {
                    if let Err(e) = handle.post_chat(&name, text).await {
                        eprintln!("チャット送信エラー: {e}");
                    }
                }
            }
        }
    }

    event_task.abort();
    handle.shutdown().await;
    Ok(())
}
