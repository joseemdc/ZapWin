//! HTTP (`http://`) and SOCKS5 (`socks5://`, `socks5h://`) proxy support for WhatsApp WebSocket and HTTP requests.

use std::sync::{OnceLock, RwLock};
use std::time::Duration;

use tokio::io::{AsyncRead, AsyncReadExt, AsyncWrite, AsyncWriteExt};
use tokio::net::TcpStream;
use whatsapp_rust::transport::{
    Connector, Transport, TransportEvent, TransportFactory, default_tls_connector, from_websocket,
};
use whatsapp_rust::wacore::net::{TransportError, WHATSAPP_WEB_ORIGIN, WHATSAPP_WEB_WS_URL};

const CONNECT_TIMEOUT: Duration = Duration::from_secs(20);
const MAX_REPLY: usize = 8 * 1024;

#[derive(Clone, Copy, Debug, PartialEq, Eq)]
enum Scheme {
    Http,
    Socks5,
    Socks5h,
}

#[derive(Clone, PartialEq, Eq)]
pub struct ProxyConfig {
    scheme: Scheme,
    host: String,
    port: u16,
    auth: Option<(String, String)>,
    url: String,
}

impl ProxyConfig {
    pub fn parse(raw: &str) -> Result<Self, String> {
        let trimmed = raw.trim();
        if trimmed.is_empty() {
            return Err("La dirección del proxy está vacía.".to_owned());
        }
        let with_scheme = if trimmed.contains("://") {
            trimmed.to_owned()
        } else {
            format!("http://{trimmed}")
        };
        let uri: http::Uri = with_scheme
            .parse()
            .map_err(|_| "Introduce un proxy válido, p. ej. socks5://127.0.0.1:1080 o http://127.0.0.1:8080".to_owned())?;
        let scheme = match uri.scheme_str().unwrap_or("http").to_ascii_lowercase().as_str() {
            "http" => Scheme::Http,
            "socks5" | "socks" => Scheme::Socks5,
            "socks5h" => Scheme::Socks5h,
            _ => return Err("Usa un proxy http://, socks5:// o socks5h://".to_owned()),
        };

        let authority = uri
            .authority()
            .ok_or_else(|| "El proxy necesita un host válido.".to_owned())?
            .as_str();
        let (auth, host_port) = if let Some((userinfo, hp)) = authority.rsplit_once('@') {
            let (u, p) = userinfo.split_once(':').unwrap_or((userinfo, ""));
            (Some((percent_decode(u), percent_decode(p))), hp)
        } else {
            (None, authority)
        };

        let (host, port_opt) = if let Some(rest) = host_port.strip_prefix('[') {
            if let Some((ipv6, after)) = rest.split_once(']') {
                let p = after.strip_prefix(':').and_then(|s| s.parse::<u16>().ok());
                (ipv6.to_owned(), p)
            } else {
                return Err("Dirección IPv6 de proxy no válida.".to_owned());
            }
        } else if let Some((h, p_str)) = host_port.rsplit_once(':') {
            (h.to_owned(), p_str.parse::<u16>().ok())
        } else {
            (host_port.to_owned(), None)
        };

        if host.trim().is_empty() {
            return Err("El proxy necesita un host.".to_owned());
        }

        let port = port_opt.unwrap_or(match scheme {
            Scheme::Http => 8080,
            Scheme::Socks5 | Scheme::Socks5h => 1080,
        });

        let scheme_name = match scheme {
            Scheme::Http => "http",
            Scheme::Socks5 => "socks5",
            Scheme::Socks5h => "socks5h",
        };
        let creds = match &auth {
            Some((u, p)) if !p.is_empty() => format!("{u}:{p}@"),
            Some((u, _)) => format!("{u}@"),
            None => String::new(),
        };
        let host_fmt = if host.contains(':') {
            format!("[{host}]")
        } else {
            host.clone()
        };
        Ok(Self {
            scheme,
            host,
            port,
            auth,
            url: format!("{scheme_name}://{creds}{host_fmt}:{port}"),
        })
    }

    pub fn redacted(&self) -> String {
        match (&self.auth, self.url.split_once('@')) {
            (Some((user, _)), Some((_, rest))) => {
                let scheme = self.url.split("://").next().unwrap_or("http");
                format!("{scheme}://{user}:***@{rest}")
            }
            _ => self.url.clone(),
        }
    }

    pub async fn connect(&self, host: &str, port: u16) -> std::io::Result<TcpStream> {
        let mut stream = TcpStream::connect((self.host.as_str(), self.port)).await?;
        let _ = stream.set_nodelay(true);
        match self.scheme {
            Scheme::Http => self.http_connect(&mut stream, host, port).await?,
            Scheme::Socks5 | Scheme::Socks5h => self.socks5_connect(&mut stream, host, port).await?,
        }
        Ok(stream)
    }

    async fn http_connect<S: AsyncRead + AsyncWrite + Unpin>(
        &self,
        stream: &mut S,
        host: &str,
        port: u16,
    ) -> std::io::Result<()> {
        let target = if host.contains(':') {
            format!("[{host}]:{port}")
        } else {
            format!("{host}:{port}")
        };
        let mut req = format!("CONNECT {target} HTTP/1.1\r\nHost: {target}\r\n");
        if let Some((user, pass)) = &self.auth {
            use base64::Engine as _;
            let token = base64::engine::general_purpose::STANDARD.encode(format!("{user}:{pass}"));
            req.push_str(&format!("Proxy-Authorization: Basic {token}\r\n"));
        }
        req.push_str("\r\n");
        stream.write_all(req.as_bytes()).await?;
        stream.flush().await?;

        let mut reply = Vec::with_capacity(256);
        while !reply.ends_with(b"\r\n\r\n") {
            if reply.len() >= MAX_REPLY {
                return Err(std::io::Error::other("Respuesta del proxy demasiado larga"));
            }
            reply.push(stream.read_u8().await?);
        }
        let line = String::from_utf8_lossy(&reply);
        let code = line
            .lines()
            .next()
            .and_then(|l| l.split_whitespace().nth(1))
            .and_then(|c| c.parse::<u16>().ok());
        match code {
            Some(200..=299) => Ok(()),
            Some(407) => Err(std::io::Error::other("El proxy rechazó las credenciales (407)")),
            Some(c) => Err(std::io::Error::other(format!("El proxy rechazó la conexión ({c})"))),
            None => Err(std::io::Error::other("Respuesta HTTP inválida del proxy")),
        }
    }

    async fn socks5_connect<S: AsyncRead + AsyncWrite + Unpin>(
        &self,
        stream: &mut S,
        host: &str,
        port: u16,
    ) -> std::io::Result<()> {
        let greeting: &[u8] = if self.auth.is_some() { &[5, 2, 0, 2] } else { &[5, 1, 0] };
        stream.write_all(greeting).await?;
        let mut choice = [0u8; 2];
        stream.read_exact(&mut choice).await?;
        if choice[0] != 5 {
            return Err(std::io::Error::other("El servidor no respondió como proxy SOCKS5"));
        }
        match (choice[1], &self.auth) {
            (0, _) => {}
            (2, Some((user, pass))) => {
                let ub = user.as_bytes();
                let pb = pass.as_bytes();
                if ub.len() > 255 || pb.len() > 255 {
                    return Err(std::io::Error::other("Credenciales SOCKS5 demasiado largas"));
                }
                let mut login = vec![1, ub.len() as u8];
                login.extend_from_slice(ub);
                login.push(pb.len() as u8);
                login.extend_from_slice(pb);
                stream.write_all(&login).await?;
                let mut status = [0u8; 2];
                stream.read_exact(&mut status).await?;
                if status[1] != 0 {
                    return Err(std::io::Error::other("Credenciales SOCKS5 rechazadas"));
                }
            }
            _ => return Err(std::io::Error::other("Método de autenticación SOCKS5 no soportado")),
        }

        let mut req = vec![5, 1, 0];
        if self.scheme == Scheme::Socks5 {
            let addr = tokio::net::lookup_host((host, port))
                .await?
                .next()
                .ok_or_else(|| std::io::Error::other(format!("No se pudo resolver {host}")))?;
            match addr.ip() {
                std::net::IpAddr::V4(ip) => {
                    req.push(1);
                    req.extend_from_slice(&ip.octets());
                }
                std::net::IpAddr::V6(ip) => {
                    req.push(4);
                    req.extend_from_slice(&ip.octets());
                }
            }
        } else {
            let hb = host.as_bytes();
            if hb.len() > 255 {
                return Err(std::io::Error::other("Host demasiado largo para SOCKS5h"));
            }
            req.push(3);
            req.push(hb.len() as u8);
            req.extend_from_slice(hb);
        }
        req.extend_from_slice(&port.to_be_bytes());
        stream.write_all(&req).await?;

        let mut head = [0u8; 4];
        stream.read_exact(&mut head).await?;
        if head[0] != 5 || head[1] != 0 {
            return Err(std::io::Error::other(format!(
                "El proxy SOCKS5 rechazó el túnel (código {})",
                head[1]
            )));
        }
        let skip = match head[3] {
            1 => 6,
            4 => 18,
            3 => stream.read_u8().await? as usize + 2,
            _ => return Err(std::io::Error::other("Tipo de dirección SOCKS5 desconocido")),
        };
        let mut rest = vec![0u8; skip];
        stream.read_exact(&mut rest).await?;
        Ok(())
    }
}

fn percent_decode(value: &str) -> String {
    let bytes = value.as_bytes();
    let mut out = Vec::with_capacity(bytes.len());
    let mut i = 0;
    while i < bytes.len() {
        if bytes[i] == b'%' {
            if let Some(b) = value.get(i + 1..i + 3).and_then(|h| u8::from_str_radix(h, 16).ok()) {
                out.push(b);
                i += 3;
                continue;
            }
        }
        out.push(bytes[i]);
        i += 1;
    }
    String::from_utf8_lossy(&out).into_owned()
}

static GLOBAL_PROXY: OnceLock<RwLock<Option<ProxyConfig>>> = OnceLock::new();

fn proxy_store() -> &'static RwLock<Option<ProxyConfig>> {
    GLOBAL_PROXY.get_or_init(|| RwLock::new(None))
}

pub fn set_global_proxy(raw: &str) -> Result<Option<ProxyConfig>, String> {
    let trimmed = raw.trim();
    let parsed = if trimmed.is_empty() {
        None
    } else {
        Some(ProxyConfig::parse(trimmed)?)
    };
    *proxy_store().write().unwrap_or_else(|e| e.into_inner()) = parsed.clone();
    Ok(parsed)
}

pub fn current_proxy() -> Option<ProxyConfig> {
    proxy_store().read().unwrap_or_else(|e| e.into_inner()).clone()
}

pub fn ureq_proxy() -> Option<ureq::Proxy> {
    if let Some(cfg) = current_proxy() {
        ureq::Proxy::new(&cfg.url).ok()
    } else {
        ureq::Proxy::try_from_env()
    }
}

pub struct ProxyTransportFactory {
    proxy: ProxyConfig,
    connector: OnceLock<Connector>,
}

impl ProxyTransportFactory {
    pub fn new(proxy: ProxyConfig) -> Self {
        Self {
            proxy,
            connector: OnceLock::new(),
        }
    }

    async fn dial(
        &self,
    ) -> anyhow::Result<(
        std::sync::Arc<dyn Transport>,
        async_channel::Receiver<TransportEvent>,
    )> {
        let uri: http::Uri = WHATSAPP_WEB_WS_URL.parse()?;
        let host = uri.host().unwrap_or("web.whatsapp.com").to_owned();
        let port = uri.port_u16().unwrap_or(443);
        let tcp = tokio::time::timeout(CONNECT_TIMEOUT, self.proxy.connect(&host, port))
            .await
            .map_err(|_| anyhow::anyhow!("Tiempo de espera agotado conectando al proxy {}", self.proxy.redacted()))?
            .map_err(|e| anyhow::anyhow!("Error de proxy {}: {e}", self.proxy.redacted()))?;

        let tls = match self.connector.get() {
            Some(c) => c,
            None => {
                let fresh = default_tls_connector()?;
                self.connector.get_or_init(|| fresh)
            }
        };
        let tls_stream = tls
            .wrap(&host, tcp)
            .await
            .map_err(|e| anyhow::anyhow!("Fallo TLS a través del proxy: {e}"))?;
        let (ws, _) = tokio_websockets::ClientBuilder::from_uri(uri)
            .add_header(
                http::header::ORIGIN,
                http::HeaderValue::from_static(WHATSAPP_WEB_ORIGIN),
            )?
            .connect_on(tls_stream)
            .await
            .map_err(|e| anyhow::anyhow!("Fallo WebSocket a través del proxy: {e}"))?;
        Ok(from_websocket(ws))
    }
}

#[whatsapp_rust::async_trait]
impl TransportFactory for ProxyTransportFactory {
    async fn create_transport(
        &self,
    ) -> Result<
        (
            std::sync::Arc<dyn Transport>,
            async_channel::Receiver<TransportEvent>,
        ),
        TransportError,
    > {
        Ok(self.dial().await?)
    }
}
