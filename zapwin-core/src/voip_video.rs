//! Bidirectional H.264 video bridge between `whatsapp-rust` VoIP (`VideoSource`/`VideoSink`)
//! and the WinUI 3 frontend over a private localhost TCP stream.
//!
//! Wire format on 127.0.0.1:<port> (both directions):
//!   [u16 LE width][u16 LE height][u32 LE byte_len][BGRA8 pixels (width * height * 4 bytes)]

use std::sync::Arc;
use std::sync::atomic::{AtomicBool, Ordering};

use anyhow::{Result, anyhow};
use openh264::decoder::Decoder;
use openh264::encoder::{BitRate, Encoder, EncoderConfig, FrameRate};
use openh264::formats::{YUVBuffer, YUVSource};
use tokio::io::{AsyncReadExt, AsyncWriteExt};
use tokio::net::TcpListener;
use whatsapp_rust::voip::VideoFrame;

const MAX_FRAME_DIM: usize = 1280;

pub struct VideoBridgeHandles {
    pub local_port: u16,
    pub video_source_rx: async_channel::Receiver<Vec<u8>>,
    pub video_sink_tx: async_channel::Sender<VideoFrame>,
    pub camera_enabled: Arc<AtomicBool>,
    pub stop_flag: Arc<AtomicBool>,
}

pub async fn spawn_video_bridge() -> Result<VideoBridgeHandles> {
    let listener = TcpListener::bind("127.0.0.1:0")
        .await
        .map_err(|e| anyhow!("No se pudo abrir socket local de vídeo: {e}"))?;
    let local_port = listener.local_addr()?.port();

    // Channels connected to whatsapp-rust VoIP facade
    let (h264_out_tx, video_source_rx) = async_channel::bounded::<Vec<u8>>(8);
    let (video_sink_tx, h264_in_rx) = async_channel::bounded::<VideoFrame>(16);

    let camera_enabled = Arc::new(AtomicBool::new(true));
    let stop_flag = Arc::new(AtomicBool::new(false));

    let cam_flag = camera_enabled.clone();
    let stop_accept = stop_flag.clone();

    tokio::spawn(async move {
        let Ok((stream, _)) = listener.accept().await else {
            return;
        };
        let _ = stream.set_nodelay(true);
        let (mut reader, mut writer) = stream.into_split();

        // Channel for raw BGRA frames coming from C# webcam -> H.264 encoder thread
        let (raw_cam_tx, raw_cam_rx) = async_channel::bounded::<(usize, usize, Vec<u8>)>(3);
        // Channel for decoded remote BGRA frames -> TCP writer -> C# UI
        let (remote_bgra_tx, remote_bgra_rx) = async_channel::bounded::<(u16, u16, Vec<u8>)>(3);

        // Task 1: Read BGRA frames from C# over TCP
        let stop_r = stop_accept.clone();
        let cam_r = cam_flag.clone();
        tokio::spawn(async move {
            let mut hdr = [0u8; 8];
            while !stop_r.load(Ordering::Relaxed) {
                if reader.read_exact(&mut hdr).await.is_err() {
                    break;
                }
                let w = u16::from_le_bytes([hdr[0], hdr[1]]) as usize;
                let h = u16::from_le_bytes([hdr[2], hdr[3]]) as usize;
                let len = u32::from_le_bytes([hdr[4], hdr[5], hdr[6], hdr[7]]) as usize;
                if w == 0 || h == 0 || w > MAX_FRAME_DIM || h > MAX_FRAME_DIM || len != w * h * 4 {
                    break;
                }
                let mut buf = vec![0u8; len];
                if reader.read_exact(&mut buf).await.is_err() {
                    break;
                }
                if cam_r.load(Ordering::Relaxed) {
                    let _ = raw_cam_tx.try_send((w, h, buf));
                }
            }
        });

        // Task 2: Write decoded remote BGRA frames to C# over TCP
        let stop_w = stop_accept.clone();
        tokio::spawn(async move {
            while !stop_w.load(Ordering::Relaxed) {
                let Ok((w, h, bgra)) = remote_bgra_rx.recv().await else {
                    break;
                };
                let mut hdr = [0u8; 8];
                hdr[0..2].copy_from_slice(&w.to_le_bytes());
                hdr[2..4].copy_from_slice(&h.to_le_bytes());
                hdr[4..8].copy_from_slice(&(bgra.len() as u32).to_le_bytes());
                if writer.write_all(&hdr).await.is_err() {
                    break;
                }
                if writer.write_all(&bgra).await.is_err() {
                    break;
                }
            }
        });

        // Blocking thread 3: OpenH264 Encoder (BGRA -> I420 -> H.264 Annex-B -> whatsapp-rust)
        let stop_enc = stop_accept.clone();
        std::thread::spawn(move || {
            let make_encoder = || {
                let config = EncoderConfig::new()
                    .bitrate(BitRate::from_bps(950_000))
                    .max_frame_rate(FrameRate::from_hz(15.0))
                    .skip_frames(false);
                Encoder::with_api_config(openh264::OpenH264API::from_source(), config).ok()
            };
            let Some(mut encoder) = make_encoder() else {
                return;
            };
            let mut last_dims: (usize, usize) = (0, 0);
            let mut frame_idx: u64 = 0;
            while !stop_enc.load(Ordering::Relaxed) {
                let Ok((w, h, bgra)) = raw_cam_rx.recv_blocking() else {
                    break;
                };
                // Ensure even dimensions for YUV420
                let ew = w & !1;
                let eh = h & !1;
                if ew < 16 || eh < 16 {
                    continue;
                }
                if last_dims != (ew, eh) {
                    if last_dims != (0, 0) {
                        if let Some(fresh) = make_encoder() {
                            encoder = fresh;
                        }
                    }
                    last_dims = (ew, eh);
                    frame_idx = 0;
                }
                let yuv_bytes = bgra_to_i420(&bgra, w, ew, eh);
                let yuv = YUVBuffer::from_vec(yuv_bytes, ew, eh);
                if frame_idx % 30 == 0 {
                    encoder.force_intra_frame();
                }
                frame_idx += 1;
                if let Ok(bitstream) = encoder.encode(&yuv) {
                    let nal = bitstream.to_vec();
                    if !nal.is_empty() {
                        let _ = h264_out_tx.try_send(nal);
                    }
                }
            }
        });

        // Blocking thread 4: OpenH264 Decoder (whatsapp-rust H.264 Annex-B -> YUV420 -> BGRA -> C#)
        let stop_dec = stop_accept.clone();
        std::thread::spawn(move || {
            let Ok(mut decoder) = Decoder::new() else {
                return;
            };
            while !stop_dec.load(Ordering::Relaxed) {
                let Ok(frame) = h264_in_rx.recv_blocking() else {
                    break;
                };
                if frame.data.is_empty() {
                    continue;
                }
                if let Ok(Some(yuv)) = decoder.decode(&frame.data) {
                    let (w, h) = yuv.dimensions();
                    if w > 0 && h > 0 && w <= MAX_FRAME_DIM && h <= MAX_FRAME_DIM {
                        let bgra = yuv_to_bgra(&yuv, w, h);
                        let _ = remote_bgra_tx.try_send((w as u16, h as u16, bgra));
                    }
                }
            }
        });
    });

    Ok(VideoBridgeHandles {
        local_port,
        video_source_rx,
        video_sink_tx,
        camera_enabled,
        stop_flag,
    })
}

fn bgra_to_i420(bgra: &[u8], src_w: usize, w: usize, h: usize) -> Vec<u8> {
    let y_size = w * h;
    let uv_size = (w / 2) * (h / 2);
    let mut out = vec![0u8; y_size + 2 * uv_size];
    let (y_plane, uv_planes) = out.split_at_mut(y_size);
    let (u_plane, v_plane) = uv_planes.split_at_mut(uv_size);

    for row in 0..h {
        let src_row = row * src_w * 4;
        let y_row = row * w;
        for col in 0..w {
            let idx = src_row + col * 4;
            let b = bgra[idx] as i32;
            let g = bgra[idx + 1] as i32;
            let r = bgra[idx + 2] as i32;
            let y = ((66 * r + 129 * g + 25 * b + 128) >> 8) + 16;
            y_plane[y_row + col] = y.clamp(0, 255) as u8;
            if (row & 1) == 0 && (col & 1) == 0 {
                let u = ((-38 * r - 74 * g + 112 * b + 128) >> 8) + 128;
                let v = ((112 * r - 94 * g - 18 * b + 128) >> 8) + 128;
                let uv_idx = (row / 2) * (w / 2) + (col / 2);
                u_plane[uv_idx] = u.clamp(0, 255) as u8;
                v_plane[uv_idx] = v.clamp(0, 255) as u8;
            }
        }
    }
    out
}

fn yuv_to_bgra<Y: YUVSource>(yuv: &Y, w: usize, h: usize) -> Vec<u8> {
    let (y_stride, u_stride, v_stride) = yuv.strides();
    let y_plane = yuv.y();
    let u_plane = yuv.u();
    let v_plane = yuv.v();
    let mut out = vec![255u8; w * h * 4];

    for row in 0..h {
        let y_row = row * y_stride;
        let u_row = (row / 2) * u_stride;
        let v_row = (row / 2) * v_stride;
        let dst_row = row * w * 4;
        for col in 0..w {
            let y = y_plane[y_row + col] as i32 - 16;
            let u = u_plane[u_row + (col / 2)] as i32 - 128;
            let v = v_plane[v_row + (col / 2)] as i32 - 128;
            let c = 298 * y.max(0);
            let r = ((c + 409 * v + 128) >> 8).clamp(0, 255) as u8;
            let g = ((c - 100 * u - 208 * v + 128) >> 8).clamp(0, 255) as u8;
            let b = ((c + 516 * u + 128) >> 8).clamp(0, 255) as u8;
            let idx = dst_row + col * 4;
            out[idx] = b;
            out[idx + 1] = g;
            out[idx + 2] = r;
            out[idx + 3] = 255;
        }
    }
    out
}
