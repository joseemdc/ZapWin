//! Import sticker packs from `.wastickers` / `.zip` archives and `https://signal.art/addstickers/...` links.

use std::io::Read;
use std::path::Path;

const MAX_ENTRY_BYTES: u64 = 8 * 1024 * 1024;
const MAX_ARCHIVE_BYTES: u64 = 64 * 1024 * 1024;

const SIGNAL_CA: &str = "-----BEGIN CERTIFICATE-----\n\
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\n\
9qfgAJizyy3kqM4lOwBH\n\
-----END CERTIFICATE-----";

fn read_bounded(entry: &mut impl Read, budget: &mut u64) -> Option<Vec<u8>> {
    let limit = MAX_ENTRY_BYTES.min(*budget);
    let mut bytes = Vec::new();
    let read = entry.by_ref().take(limit + 1).read_to_end(&mut bytes);
    *budget = budget.saturating_sub(bytes.len() as u64);
    (read.is_ok() && bytes.len() as u64 <= limit).then_some(bytes)
}

pub fn parse_signal_url(url: &str) -> Result<(String, [u8; 32]), String> {
    let tail = url.rsplit('#').next().unwrap_or(url);
    let mut id = None;
    let mut key = None;
    for part in tail.split(['&', '?', ';']) {
        if let Some(v) = part.strip_prefix("pack_id=") {
            id = Some(v.trim().to_ascii_lowercase());
        }
        if let Some(v) = part.strip_prefix("pack_key=") {
            key = Some(v.trim().to_ascii_lowercase());
        }
    }
    let id = id
        .filter(|s| s.len() == 32 && s.bytes().all(|b| b.is_ascii_hexdigit()))
        .ok_or_else(|| "Falta pack_id válido en el enlace signal.art".to_owned())?;
    let key = key
        .and_then(|s| hex_bytes_32(&s))
        .ok_or_else(|| "Falta pack_key válido en el enlace signal.art".to_owned())?;
    Ok((id, key))
}

fn hex_bytes_32(hex: &str) -> Option<[u8; 32]> {
    if hex.len() != 64 {
        return None;
    }
    let mut out = [0u8; 32];
    for (i, b) in out.iter_mut().enumerate() {
        *b = u8::from_str_radix(&hex[i * 2..i * 2 + 2], 16).ok()?;
    }
    Some(out)
}

fn decrypt_signal_blob(payload: &[u8], pack_key: &[u8; 32]) -> Result<Vec<u8>, String> {
    use aes::cipher::{BlockModeDecrypt, KeyInit, KeyIvInit, block_padding::Pkcs7};
    use hmac::{Hmac, Mac};
    use sha2::Sha256;

    if payload.len() < 64 {
        return Err("Datos del sticker Signal incompletos.".to_owned());
    }
    let mut keys = [0u8; 64];
    hkdf::Hkdf::<Sha256>::new(Some(&[0u8; 32]), pack_key)
        .expand(b"Sticker Pack", &mut keys)
        .map_err(|_| "No se pudo derivar la clave del pack.".to_owned())?;
    let (aes_key, mac_key) = keys.split_at(32);
    let (iv, rest) = payload.split_at(16);
    let (ciphertext, mac) = rest.split_at(rest.len() - 32);

    let mut hmac = <Hmac<Sha256> as KeyInit>::new_from_slice(mac_key)
        .map_err(|_| "Clave HMAC inválida.".to_owned())?;
    hmac.update(iv);
    hmac.update(ciphertext);
    hmac.verify_slice(mac)
        .map_err(|_| "La clave del pack Signal no coincide.".to_owned())?;

    let iv_arr: [u8; 16] = iv.try_into().map_err(|_| "IV inválido")?;
    let key_arr: [u8; 32] = aes_key.try_into().map_err(|_| "Clave AES inválida")?;
    cbc::Decryptor::<aes::Aes256>::new(&key_arr.into(), &iv_arr.into())
        .decrypt_padded_vec::<Pkcs7>(ciphertext)
        .map_err(|_| "No se pudo descifrar el pack de Signal.".to_owned())
}

fn parse_signal_manifest(bytes: &[u8]) -> Result<(String, Vec<u64>), String> {
    let mut title = String::new();
    let mut ids = Vec::new();
    let mut pos = 0;
    while pos < bytes.len() {
        let (field, wire) = read_tag(bytes, &mut pos)?;
        match (field, wire) {
            (1, 2) => {
                title = String::from_utf8_lossy(read_chunk(bytes, &mut pos)?).into_owned();
            }
            (4, 2) => {
                let sticker = read_chunk(bytes, &mut pos)?;
                let mut inner = 0;
                let mut id = None;
                while inner < sticker.len() {
                    let (f, w) = read_tag(sticker, &mut inner)?;
                    if (f, w) == (1, 0) {
                        id = Some(read_varint(sticker, &mut inner)?);
                    } else {
                        skip_field(sticker, &mut inner, w)?;
                    }
                }
                if let Some(id) = id {
                    ids.push(id);
                }
            }
            _ => skip_field(bytes, &mut pos, wire)?,
        }
    }
    Ok((title, ids))
}

fn read_varint(bytes: &[u8], pos: &mut usize) -> Result<u64, String> {
    let mut val = 0u64;
    for shift in 0..10 {
        let b = *bytes.get(*pos).ok_or_else(|| "Manifiesto incompleto".to_owned())?;
        *pos += 1;
        val |= u64::from(b & 0x7f) << (shift * 7);
        if b & 0x80 == 0 {
            return Ok(val);
        }
    }
    Err("Varint inválido en manifiesto".to_owned())
}

fn read_tag(bytes: &[u8], pos: &mut usize) -> Result<(u64, u64), String> {
    let tag = read_varint(bytes, pos)?;
    Ok((tag >> 3, tag & 7))
}

fn read_chunk<'a>(bytes: &'a [u8], pos: &mut usize) -> Result<&'a [u8], String> {
    let len = read_varint(bytes, pos)? as usize;
    let end = pos
        .checked_add(len)
        .filter(|&e| e <= bytes.len())
        .ok_or_else(|| "Manifiesto truncado".to_owned())?;
    let slice = &bytes[*pos..end];
    *pos = end;
    Ok(slice)
}

fn skip_field(bytes: &[u8], pos: &mut usize, wire: u64) -> Result<(), String> {
    match wire {
        0 => {
            read_varint(bytes, pos)?;
        }
        1 => *pos += 8,
        2 => {
            read_chunk(bytes, pos)?;
        }
        5 => *pos += 4,
        _ => return Err("Campo desconocido en manifiesto".to_owned()),
    }
    if *pos > bytes.len() {
        return Err("Manifiesto truncado".to_owned());
    }
    Ok(())
}

pub fn load_signal_pack_raw(url: &str) -> Result<(String, Vec<(String, Vec<u8>)>), String> {
    use ureq::tls::{Certificate, RootCerts, TlsConfig};

    let (id, key) = parse_signal_url(url)?;
    let ca = Certificate::from_pem(SIGNAL_CA.as_bytes())
        .map_err(|e| format!("Certificado Signal inválido: {e}"))?;
    let tls = TlsConfig::builder()
        .root_certs(RootCerts::new_with_certs(&[ca]))
        .build();
    let agent: ureq::Agent = ureq::Agent::config_builder()
        .tls_config(tls)
        .proxy(crate::proxy::ureq_proxy())
        .timeout_global(Some(std::time::Duration::from_secs(20)))
        .build()
        .into();

    let manifest_enc = agent
        .get(&format!("https://cdn.signal.org/stickers/{id}/manifest.proto"))
        .call()
        .map_err(|e| format!("Error descargando manifiesto Signal: {e}"))?
        .body_mut()
        .read_to_vec()
        .map_err(|e| format!("Error leyendo manifiesto Signal: {e}"))?;
    let manifest = decrypt_signal_blob(&manifest_enc, &key)?;
    let (title, ids) = parse_signal_manifest(&manifest)?;
    if ids.is_empty() {
        return Err("Este pack no contiene stickers.".to_owned());
    }

    let mut blobs: Vec<Option<Vec<u8>>> = vec![None; ids.len()];
    let lane = ids.len().div_ceil(6).max(1);
    std::thread::scope(|scope| {
        for (chunk, out) in ids.chunks(lane).zip(blobs.chunks_mut(lane)) {
            let id_ref = &id;
            let key_ref = &key;
            let agent_ref = &agent;
            scope.spawn(move || {
                for (sid, slot) in chunk.iter().zip(out) {
                    if let Ok(mut resp) = agent_ref
                        .get(&format!("https://cdn.signal.org/stickers/{id_ref}/full/{sid}"))
                        .call()
                    {
                        if let Ok(enc) = resp.body_mut().read_to_vec() {
                            if let Ok(dec) = decrypt_signal_blob(&enc, key_ref) {
                                *slot = Some(dec);
                            }
                        }
                    }
                }
            });
        }
    });

    let mut entries = Vec::new();
    for (idx, opt) in blobs.into_iter().enumerate() {
        if let Some(bytes) = opt {
            let ext = if bytes.starts_with(b"RIFF") {
                "webp"
            } else if bytes.starts_with(b"\x89PNG") {
                "png"
            } else {
                "webp"
            };
            entries.push((format!("sig_{idx}.{ext}"), bytes));
        }
    }
    let clean_title = if title.trim().is_empty() {
        "Signal Pack".to_owned()
    } else {
        title.trim().to_owned()
    };
    Ok((clean_title, entries))
}

pub fn load_archive_pack_raw(path: &Path) -> Result<(String, Vec<(String, Vec<u8>)>), String> {
    let file = std::fs::File::open(path)
        .map_err(|e| format!("No se pudo abrir el archivo de stickers: {e}"))?;
    let mut zip = zip::ZipArchive::new(file)
        .map_err(|e| format!("El archivo no es un pack .wastickers o .zip válido: {e}"))?;
    let mut title: Option<String> = None;
    let mut entries: Vec<(String, Vec<u8>)> = Vec::new();
    let mut budget = MAX_ARCHIVE_BYTES;

    for i in 0..zip.len() {
        if budget == 0 {
            break;
        }
        let Ok(mut entry) = zip.by_index(i) else {
            continue;
        };
        if entry.is_dir() {
            continue;
        }
        let Ok(raw_name) = entry.name() else {
            continue;
        };
        let name_lower = raw_name.to_ascii_lowercase();
        let Some(bytes) = read_bounded(&mut entry, &mut budget) else {
            continue;
        };
        if name_lower.ends_with("title.txt") {
            let t = String::from_utf8_lossy(&bytes).trim().to_owned();
            if !t.is_empty() {
                title = Some(t);
            }
            continue;
        }
        let is_img = [".webp", ".png", ".jpg", ".jpeg"]
            .iter()
            .any(|ext| name_lower.ends_with(ext));
        if is_img && !name_lower.contains("tray") {
            entries.push((name_lower, bytes));
        }
    }
    entries.sort_by(|a, b| a.0.cmp(&b.0));
    let pack_name = title
        .or_else(|| path.file_stem().map(|s| s.to_string_lossy().into_owned()))
        .filter(|s| !s.trim().is_empty())
        .unwrap_or_else(|| "Pack importado".to_owned());
    Ok((pack_name, entries))
}
