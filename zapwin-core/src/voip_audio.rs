//! Native Windows WASAPI microphone and speaker streams for `whatsapp-rust` VoIP (MLOW 16 kHz mono).

use std::sync::Arc;
use std::sync::atomic::{AtomicBool, Ordering};

use anyhow::{Result, anyhow};
use cpal::traits::{DeviceTrait, HostTrait, StreamTrait};
use cpal::{Sample, SampleFormat, StreamConfig};
use ringbuf::HeapRb;
use ringbuf::traits::{Consumer, Producer, Split};

const WA_RATE: u32 = 16_000;
const FRAME_SAMPLES: usize = 960; // 60 ms @ 16 kHz

fn default_config(device: &cpal::Device, input: bool) -> Result<(StreamConfig, SampleFormat)> {
    let supported = if input {
        device
            .default_input_config()
            .map_err(|e| anyhow!("No se pudo obtener la configuración del micrófono: {e}"))?
    } else {
        device
            .default_output_config()
            .map_err(|e| anyhow!("No se pudo obtener la configuración del altavoz: {e}"))?
    };
    let fmt = supported.sample_format();
    Ok((supported.into(), fmt))
}

fn resample_linear(src: &[i16], src_rate: u32, dst_rate: u32) -> Vec<i16> {
    if src.is_empty() || src_rate == dst_rate {
        return src.to_vec();
    }
    let out_len = ((src.len() as u64 * dst_rate as u64) / src_rate as u64).max(1) as usize;
    let mut out = Vec::with_capacity(out_len);
    let ratio = src_rate as f64 / dst_rate as f64;
    for i in 0..out_len {
        let pos = i as f64 * ratio;
        let idx = (pos as usize).min(src.len() - 1);
        let next = (idx + 1).min(src.len() - 1);
        let frac = pos - idx as f64;
        let v = src[idx] as f64 * (1.0 - frac) + src[next] as f64 * frac;
        out.push(v.clamp(i16::MIN as f64, i16::MAX as f64) as i16);
    }
    out
}

pub fn list_audio_devices() -> (Vec<String>, Vec<String>) {
    let host = cpal::default_host();
    let mut mics = Vec::new();
    if let Ok(inputs) = host.input_devices() {
        for dev in inputs {
            if let Ok(name) = dev.name() {
                let clean = name.trim().to_owned();
                if !clean.is_empty() && !mics.contains(&clean) {
                    mics.push(clean);
                }
            }
        }
    }
    let mut speakers = Vec::new();
    if let Ok(outputs) = host.output_devices() {
        for dev in outputs {
            if let Ok(name) = dev.name() {
                let clean = name.trim().to_owned();
                if !clean.is_empty() && !speakers.contains(&clean) {
                    speakers.push(clean);
                }
            }
        }
    }
    (mics, speakers)
}

fn select_device(host: &cpal::Host, input: bool, preferred: Option<&str>) -> Option<cpal::Device> {
    if let Some(target) = preferred.map(str::trim).filter(|s| !s.is_empty()) {
        let iter_res = if input {
            host.input_devices()
        } else {
            host.output_devices()
        };
        if let Ok(mut iter) = iter_res {
            if let Some(found) = iter.find(|d| {
                d.name()
                    .ok()
                    .is_some_and(|n| n.trim().eq_ignore_ascii_case(target))
            }) {
                return Some(found);
            }
        }
    }
    if input {
        host.default_input_device()
    } else {
        host.default_output_device()
    }
}

pub fn spawn_mic(
    muted: Arc<AtomicBool>,
    preferred_device: Option<&str>,
) -> Result<async_channel::Receiver<Vec<i16>>> {
    let host = cpal::default_host();
    let device = select_device(&host, true, preferred_device)
        .ok_or_else(|| anyhow!("No hay micrófono disponible"))?;
    let (config, format) = default_config(&device, true)?;
    let src_rate = config.sample_rate.0;
    let channels = config.channels as usize;

    let ring = HeapRb::<i16>::new((src_rate as usize).max(16_000));
    let (prod, mut cons) = ring.split();

    let (tx, rx) = async_channel::bounded::<Vec<i16>>(32);
    let alive = Arc::new(AtomicBool::new(true));

    // Drain task: resamples native WASAPI rate -> 16 kHz mono 960-sample frames
    let alive_drain = alive.clone();
    let tx_drain = tx.clone();
    tokio::spawn(async move {
        let mut pending_16k: Vec<i16> = Vec::with_capacity(FRAME_SAMPLES * 2);
        let mut scratch: Vec<i16> = Vec::with_capacity(2048);
        let mut interval = tokio::time::interval(std::time::Duration::from_millis(20));

        while alive_drain.load(Ordering::Relaxed) && !tx_drain.is_closed() {
            interval.tick().await;
            scratch.clear();
            while let Some(s) = cons.try_pop() {
                scratch.push(s);
            }
            if !scratch.is_empty() {
                let resampled = resample_linear(&scratch, src_rate, WA_RATE);
                pending_16k.extend_from_slice(&resampled);
            }
            while pending_16k.len() >= FRAME_SAMPLES {
                let mut frame: Vec<i16> = pending_16k.drain(..FRAME_SAMPLES).collect();
                if muted.load(Ordering::Relaxed) {
                    frame.fill(0);
                }
                if tx_drain.send(frame).await.is_err() {
                    alive_drain.store(false, Ordering::Relaxed);
                    break;
                }
            }
        }
    });

    let teardown = tx.clone();
    let alive_thread = alive;
    std::thread::spawn(move || {
        if let Ok(stream) = build_input_stream(&device, &config, format, channels, prod) {
            if stream.play().is_ok() {
                while !teardown.is_closed() && alive_thread.load(Ordering::Relaxed) {
                    std::thread::park_timeout(std::time::Duration::from_millis(200));
                }
            }
        }
        alive_thread.store(false, Ordering::Relaxed);
    });

    Ok(rx)
}

fn build_input_stream<P>(
    device: &cpal::Device,
    config: &StreamConfig,
    format: SampleFormat,
    channels: usize,
    mut prod: P,
) -> Result<cpal::Stream>
where
    P: Producer<Item = i16> + Send + 'static,
{
    macro_rules! build {
        ($t:ty) => {{
            let mut mono: Vec<i16> = Vec::with_capacity(2048);
            device
                .build_input_stream(
                    config,
                    move |data: &[$t], _| {
                        mono.clear();
                        for frame in data.chunks(channels) {
                            let mut sum = 0i32;
                            for &s in frame {
                                sum += i16::from_sample(s) as i32;
                            }
                            mono.push((sum / channels.max(1) as i32) as i16);
                        }
                        let _ = prod.push_slice(&mono);
                    },
                    |_| {},
                    None,
                )
                .map_err(|e| anyhow!("mic stream: {e}"))
        }};
    }
    match format {
        SampleFormat::I8 => build!(i8),
        SampleFormat::I16 => build!(i16),
        SampleFormat::I32 => build!(i32),
        SampleFormat::U8 => build!(u8),
        SampleFormat::U16 => build!(u16),
        SampleFormat::U32 => build!(u32),
        SampleFormat::F32 => build!(f32),
        SampleFormat::F64 => build!(f64),
        other => Err(anyhow!("Formato de micrófono no soportado: {other:?}")),
    }
}

pub fn spawn_speaker(preferred_device: Option<&str>) -> Result<async_channel::Sender<Vec<i16>>> {
    let host = cpal::default_host();
    let device = select_device(&host, false, preferred_device)
        .ok_or_else(|| anyhow!("No hay altavoz disponible"))?;
    let (config, format) = default_config(&device, false)?;
    let dst_rate = config.sample_rate.0;
    let channels = config.channels as usize;

    let ring = HeapRb::<i16>::new((dst_rate as usize).max(16_000));
    let (mut prod, cons) = ring.split();

    // Windows WASAPI 100 ms silence pre-roll to avoid initial underruns
    let _ = prod.push_slice(&vec![0i16; dst_rate as usize / 10]);

    let (tx, rx) = async_channel::bounded::<Vec<i16>>(64);
    let teardown = Arc::new(AtomicBool::new(false));
    let teardown_drain = teardown.clone();

    tokio::spawn(async move {
        while let Ok(frame) = rx.recv().await {
            let resampled = resample_linear(&frame, WA_RATE, dst_rate);
            let _ = prod.push_slice(&resampled);
        }
        teardown_drain.store(true, Ordering::Relaxed);
    });

    std::thread::spawn(move || {
        if let Ok(stream) = build_output_stream(&device, &config, format, channels, cons) {
            if stream.play().is_ok() {
                while !teardown.load(Ordering::Relaxed) {
                    std::thread::park_timeout(std::time::Duration::from_millis(200));
                }
            }
        }
    });

    Ok(tx)
}

fn build_output_stream<C>(
    device: &cpal::Device,
    config: &StreamConfig,
    format: SampleFormat,
    channels: usize,
    mut cons: C,
) -> Result<cpal::Stream>
where
    C: Consumer<Item = i16> + Send + 'static,
{
    macro_rules! build {
        ($t:ty) => {{
            device
                .build_output_stream(
                    config,
                    move |data: &mut [$t], _| {
                        for frame in data.chunks_mut(channels) {
                            let s: i16 = cons.try_pop().unwrap_or(0);
                            let v = <$t>::from_sample(s);
                            for out in frame.iter_mut() {
                                *out = v;
                            }
                        }
                    },
                    |_| {},
                    None,
                )
                .map_err(|e| anyhow!("speaker stream: {e}"))
        }};
    }
    match format {
        SampleFormat::I8 => build!(i8),
        SampleFormat::I16 => build!(i16),
        SampleFormat::I32 => build!(i32),
        SampleFormat::U8 => build!(u8),
        SampleFormat::U16 => build!(u16),
        SampleFormat::U32 => build!(u32),
        SampleFormat::F32 => build!(f32),
        SampleFormat::F64 => build!(f64),
        other => Err(anyhow!("Formato de altavoz no soportado: {other:?}")),
    }
}
