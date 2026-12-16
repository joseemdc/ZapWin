using System.Globalization;
using System.Runtime.CompilerServices;
using System.Text.RegularExpressions;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Media;

namespace ZapWin.Services;

/// <summary>
/// Lightweight instant-switching Spanish/English localization service.
/// Supports System (auto-detect OS UI language), Español, and English with zero restart required.
/// </summary>
public static partial class Loc
{
    private static readonly ConditionalWeakTable<object, string> OriginalText = new();
    private static readonly ConditionalWeakTable<object, string> OriginalHeader = new();
    private static readonly ConditionalWeakTable<object, string> OriginalPlaceholder = new();
    private static readonly ConditionalWeakTable<object, string> OriginalTooltip = new();
    private static readonly ConditionalWeakTable<object, string> OriginalOnContent = new();
    private static readonly ConditionalWeakTable<object, string> OriginalOffContent = new();

    public static string CurrentLanguageCode { get; private set; } = "system";
    public static bool IsEnglish { get; private set; }

    static Loc()
    {
        SetLanguage("system");
    }

    public static void SetLanguage(string? code)
    {
        var norm = (code ?? "system").Trim().ToLowerInvariant();
        CurrentLanguageCode = norm is "es" or "en" ? norm : "system";
        IsEnglish = CurrentLanguageCode switch
        {
            "en" => true,
            "es" => false,
            _ => !CultureInfo.CurrentUICulture.TwoLetterISOLanguageName.Equals("es", StringComparison.OrdinalIgnoreCase)
        };
    }

    public static string T(string? spanish)
    {
        if (string.IsNullOrEmpty(spanish) || !IsEnglish)
        {
            return spanish ?? string.Empty;
        }

        if (EsToEn.TryGetValue(spanish, out var exact))
        {
            return exact;
        }

        var trimmed = spanish.Trim();
        if (EsToEn.TryGetValue(trimmed, out var trimmedMatch))
        {
            return trimmedMatch;
        }

        // Dynamic pattern translations
        if (trimmed.EndsWith(" está escribiendo…", StringComparison.Ordinal))
        {
            return trimmed[..^" está escribiendo…".Length] + " is typing…";
        }
        if (trimmed.EndsWith(" están escribiendo…", StringComparison.Ordinal))
        {
            return trimmed[..^" están escribiendo…".Length].Replace(" y ", " and ") + " are typing…";
        }
        if (trimmed.EndsWith(" está grabando audio…", StringComparison.Ordinal))
        {
            return trimmed[..^" está grabando audio…".Length] + " is recording audio…";
        }
        if (trimmed.EndsWith(" están grabando audio…", StringComparison.Ordinal))
        {
            return trimmed[..^" están grabando audio…".Length].Replace(" y ", " and ") + " are recording audio…";
        }
        if (trimmed.EndsWith(" · Conectado", StringComparison.Ordinal))
        {
            return trimmed[..^" · Conectado".Length] + " · Connected";
        }
        if (trimmed.EndsWith(" · Conectando…", StringComparison.Ordinal))
        {
            return trimmed[..^" · Conectando…".Length] + " · Connecting…";
        }
        if (trimmed.StartsWith("Proxy configurado (", StringComparison.Ordinal) && trimmed.EndsWith("). Reconectando…", StringComparison.Ordinal))
        {
            var inner = trimmed["Proxy configurado (".Length..^"). Reconectando…".Length];
            return $"Proxy configured ({inner}). Reconnecting…";
        }
        if (trimmed.StartsWith("Contacto «", StringComparison.Ordinal) && trimmed.EndsWith("» guardado.", StringComparison.Ordinal))
        {
            var inner = trimmed["Contacto «".Length..^"» guardado.".Length];
            return $"Contact \"{inner}\" saved.";
        }

        var m = VotesRegex().Match(trimmed);
        if (m.Success)
        {
            return m.Groups[1].Value == "1" ? "1 vote" : $"{m.Groups[1].Value} votes";
        }

        return spanish;
    }

    [GeneratedRegex(@"^(\d+)\s+votos?$", RegexOptions.CultureInvariant)]
    private static partial Regex VotesRegex();

    public static void ApplyToVisualTree(DependencyObject? root)
    {
        if (root is null) return;
        var visited = new HashSet<object>(ReferenceEqualityComparer.Instance);
        ApplyRecursive(root, visited);
    }

    private static void ApplyRecursive(DependencyObject obj, HashSet<object> visited)
    {
        if (!visited.Add(obj)) return;

        switch (obj)
        {
            case TextBlock tb when !string.IsNullOrEmpty(tb.Text):
                ApplyString(tb, OriginalText, tb.Text, s => tb.Text = s);
                break;
            case TextBox box:
                if (!string.IsNullOrEmpty(box.PlaceholderText))
                {
                    ApplyString(box, OriginalPlaceholder, box.PlaceholderText, s => box.PlaceholderText = s);
                }
                if (box.Header is string boxHdr && !string.IsNullOrEmpty(boxHdr))
                {
                    ApplyString(box, OriginalHeader, boxHdr, s => box.Header = s);
                }
                break;
            case AutoSuggestBox asb:
                if (!string.IsNullOrEmpty(asb.PlaceholderText))
                {
                    ApplyString(asb, OriginalPlaceholder, asb.PlaceholderText, s => asb.PlaceholderText = s);
                }
                break;
            case ToggleSwitch ts:
                if (ts.Header is string tsHdr && !string.IsNullOrEmpty(tsHdr))
                {
                    ApplyString(ts, OriginalHeader, tsHdr, s => ts.Header = s);
                }
                if (ts.OnContent is string onStr && !string.IsNullOrEmpty(onStr))
                {
                    ApplyString(ts, OriginalOnContent, onStr, s => ts.OnContent = s);
                }
                if (ts.OffContent is string offStr && !string.IsNullOrEmpty(offStr))
                {
                    ApplyString(ts, OriginalOffContent, offStr, s => ts.OffContent = s);
                }
                break;
            case SelectorBarItem sbi when !string.IsNullOrEmpty(sbi.Text):
                ApplyString(sbi, OriginalText, sbi.Text, s => sbi.Text = s);
                break;
            case InfoBar ib when !string.IsNullOrEmpty(ib.Title):
                ApplyString(ib, OriginalText, ib.Title, s => ib.Title = s);
                break;
            case ComboBoxItem cbi when cbi.Content is string cbiStr && !string.IsNullOrEmpty(cbiStr):
                ApplyString(cbi, OriginalText, cbiStr, s => cbi.Content = s);
                break;
            case ButtonBase btn when btn.Content is string btnStr && !string.IsNullOrEmpty(btnStr):
                ApplyString(btn, OriginalText, btnStr, s => btn.Content = s);
                break;
            case MenuFlyoutItem mfi when !string.IsNullOrEmpty(mfi.Text):
                ApplyString(mfi, OriginalText, mfi.Text, s => mfi.Text = s);
                break;
        }

        if (ToolTipService.GetToolTip(obj) is string tip && !string.IsNullOrEmpty(tip))
        {
            ApplyString(obj, OriginalTooltip, tip, s => ToolTipService.SetToolTip(obj, s));
        }

        if (obj is ComboBox cb)
        {
            if (cb.Header is string cbHdr && !string.IsNullOrEmpty(cbHdr))
            {
                ApplyString(cb, OriginalHeader, cbHdr, s => cb.Header = s);
            }
            foreach (var item in cb.Items)
            {
                if (item is DependencyObject dep) ApplyRecursive(dep, visited);
            }
        }

        if (obj is Button b && b.Flyout is MenuFlyout bf)
        {
            ApplyMenuFlyout(bf, visited);
        }
        if (obj is UIElement uie && uie.ContextFlyout is MenuFlyout cf)
        {
            ApplyMenuFlyout(cf, visited);
        }

        int count = VisualTreeHelper.GetChildrenCount(obj);
        for (int i = 0; i < count; i++)
        {
            ApplyRecursive(VisualTreeHelper.GetChild(obj, i), visited);
        }
    }

    private static void ApplyMenuFlyout(MenuFlyout flyout, HashSet<object> visited)
    {
        foreach (var item in flyout.Items)
        {
            ApplyRecursive(item, visited);
            if (item is MenuFlyoutSubItem sub)
            {
                if (!string.IsNullOrEmpty(sub.Text))
                {
                    ApplyString(sub, OriginalText, sub.Text, s => sub.Text = s);
                }
                foreach (var child in sub.Items)
                {
                    ApplyRecursive(child, visited);
                }
            }
        }
    }

    private static void ApplyString(object target, ConditionalWeakTable<object, string> store, string current, Action<string> setter)
    {
        if (!store.TryGetValue(target, out var original))
        {
            // Only cache strings that are in our Spanish dictionary or match dynamic patterns
            if (!EsToEn.ContainsKey(current) && !EsToEn.ContainsKey(current.Trim()))
            {
                return;
            }
            original = current;
            store.Add(target, original);
        }

        var desired = IsEnglish ? T(original) : original;
        if (!string.Equals(current, desired, StringComparison.Ordinal))
        {
            setter(desired);
        }
    }

    private static readonly Dictionary<string, string> EsToEn = new(StringComparer.Ordinal)
    {
        // Navigation & sections
        ["Chats"] = "Chats",
        ["Archivados"] = "Archived",
        ["Chats archivados"] = "Archived chats",
        ["Llamadas"] = "Calls",
        ["Estados"] = "Status",
        ["Destacados"] = "Starred",
        ["Mensajes destacados"] = "Starred messages",
        ["Comunidades"] = "Communities",
        ["Comunidades y Canales"] = "Communities & Channels",
        ["Canales"] = "Channels",
        ["Ajustes"] = "Settings",
        ["Configuración"] = "Settings",

        // Chat filters & search
        ["Todos"] = "All",
        ["No leídos"] = "Unread",
        ["Grupos"] = "Groups",
        ["Buscar chats o mensajes..."] = "Search chats or messages...",
        ["Buscar chats o mensajes…"] = "Search chats or messages…",
        ["Buscar en el chat..."] = "Search in chat...",
        ["Buscar comunidades o canales..."] = "Search communities or channels...",
        ["Nuevo chat"] = "New chat",
        ["CHATS"] = "CHATS",
        ["MENSAJES"] = "MESSAGES",

        // Empty state & connection
        ["Selecciona un chat para empezar"] = "Select a chat to start",
        ["Sin vincular"] = "Not linked",
        ["Conectado"] = "Connected",
        ["Conectando…"] = "Connecting…",
        ["Desconectado"] = "Disconnected",
        ["Cifrado de extremo a extremo"] = "End-to-end encrypted",
        ["Grupo de WhatsApp"] = "WhatsApp group",
        ["En línea"] = "Online",
        ["escribiendo…"] = "typing…",
        ["grabando audio…"] = "recording audio…",

        // Composer & message actions
        ["Escribe un mensaje o @ para mencionar..."] = "Type a message or @ to mention...",
        ["Enviar mensaje"] = "Send message",
        ["Adjuntar archivo"] = "Attach file",
        ["Adjuntar"] = "Attach",
        ["Foto o vídeo"] = "Photo or video",
        ["Documento"] = "Document",
        ["Encuesta"] = "Poll",
        ["Ubicación"] = "Location",
        ["Crear sticker"] = "Create sticker",
        ["Formato de texto"] = "Text formatting",
        ["Responder"] = "Reply",
        ["Fijar"] = "Pin",
        ["Desfijar"] = "Unpin",
        ["Reenviar"] = "Forward",
        ["Editar"] = "Edit",
        ["Destacar"] = "Star",
        ["Quitar destacado"] = "Unstar",
        ["Copiar"] = "Copy",
        ["Traducir"] = "Translate",
        ["Seleccionar"] = "Select",
        ["Seleccionar mensajes"] = "Select messages",
        ["Eliminar"] = "Delete",
        ["Eliminar para mí"] = "Delete for me",
        ["Eliminar para todos"] = "Delete for everyone",
        ["Información"] = "Info",
        ["Info"] = "Info",
        ["Info del chat"] = "Chat info",
        ["Info del grupo"] = "Group info",
        ["Cerrar chat"] = "Close chat",
        ["Vaciar chat"] = "Clear chat",
        ["Copiar número"] = "Copy number",
        ["Silenciar"] = "Mute",
        ["Activar sonido"] = "Unmute",
        ["Archivar"] = "Archive",
        ["Desarchivar"] = "Unarchive",
        ["Bloquear contacto"] = "Block contact",
        ["Exportar chat…"] = "Export chat…",
        ["Exportar chat..."] = "Export chat...",
        ["Guardar sticker"] = "Save sticker",
        ["Guardar en favoritos"] = "Add to favorites",

        // Stickers / Emoji / GIF picker
        ["Emojis"] = "Emojis",
        ["GIFs"] = "GIFs",
        ["Stickers"] = "Stickers",
        ["Recientes"] = "Recent",
        ["Favoritos"] = "Favorites",
        ["Recibidos"] = "Received",
        ["Buscar emojis..."] = "Search emojis...",
        ["Buscar GIFs..."] = "Search GIFs...",

        // Settings headers & options
        ["Apariencia"] = "Appearance",
        ["Idioma"] = "Language",
        ["Idioma de la aplicación"] = "App language",
        ["Cambia el idioma de la interfaz al instante"] = "Switch the interface language instantly",
        ["Sistema"] = "System",
        ["Claro"] = "Light",
        ["Oscuro"] = "Dark",
        ["Tema"] = "Theme",
        ["Tema de la aplicación"] = "App theme",
        ["Material de ventana"] = "Window material",
        ["Material de fondo (experimental)"] = "Backdrop material (experimental)",
        ["Mica (predeterminado)"] = "Mica (default)",
        ["Mica Alt"] = "Mica Alt",
        ["Acrylic (translúcido)"] = "Acrylic (translucent)",
        ["Opacidad de Acrylic"] = "Acrylic opacity",
        ["Fondo de chat"] = "Chat wallpaper",
        ["Personalizar fondo"] = "Customize wallpaper",
        ["Notificaciones"] = "Notifications",
        ["Notificaciones de Windows"] = "Windows notifications",
        ["Sonido de notificaciones"] = "Notification sound",
        ["Privacidad"] = "Privacy",
        ["Confirmaciones de lectura"] = "Read receipts",
        ["Indicador de escribiendo"] = "Typing indicator",
        ["Visible"] = "Visible",
        ["Oculto"] = "Hidden",
        ["Activado"] = "On",
        ["Desactivado"] = "Off",
        ["Bloqueo con PIN"] = "PIN lock",
        ["Almacenamiento"] = "Storage",
        ["Almacenamiento y descargas"] = "Storage & downloads",
        ["Carpeta de descargas"] = "Downloads folder",
        ["Descarga automática"] = "Auto-download",
        ["Cuentas"] = "Accounts",
        ["Añadir cuenta"] = "Add account",
        ["Cerrar sesión"] = "Log out",
        ["Iniciar con Windows"] = "Launch at Windows startup",
        ["Minimizar a la bandeja"] = "Minimize to system tray",
        ["Enviar con Enter"] = "Press Enter to send",
        ["Mantener chats archivados"] = "Keep chats archived",
        ["Clave API de Klipy (GIFs)"] = "Klipy API key (GIFs)",

        // Calls / Status / Info
        ["Llamada de voz"] = "Voice call",
        ["Videollamada"] = "Video call",
        ["Buscar en chat"] = "Search in chat",
        ["Más opciones"] = "More options",
        ["Volver"] = "Back",
        ["Cancelar"] = "Cancel",
        ["Guardar"] = "Save",
        ["Aceptar"] = "OK",
        ["Enviar"] = "Send",
        ["Cerrar"] = "Close",
        ["Abrir"] = "Open",
        ["Cargar mensajes anteriores"] = "Load older messages",
        ["Cargando…"] = "Loading…",
        ["Avisos"] = "Announcements",
        ["Avisos de la comunidad"] = "Community announcements",
        ["Info / biografía"] = "About",
        ["Archivos compartidos"] = "Shared media",
        ["Fotos y vídeos"] = "Photos & videos",
        ["Documentos"] = "Documents",
        ["Enlaces"] = "Links",
        ["Grupos en común"] = "Groups in common",
        ["Miembros"] = "Members",
        ["Mi estado"] = "My status",
        ["Sin resultados"] = "No results",
        ["Actualizaciones"] = "Updates",
        ["Buscar actualizaciones"] = "Check for updates",
        ["Descargar e instalar"] = "Download & install",
        ["Comprobando actualizaciones…"] = "Checking for updates…",
        ["Ya tienes la última versión"] = "You're up to date",
        ["Las actualizaciones se descargan automáticamente desde GitHub Releases."] = "Updates are downloaded automatically from GitHub Releases.",
        ["Abrir llamada"] = "Open call",
        ["Compartir"] = "Share screen",
        ["Detener"] = "Stop",
        ["Mantener siempre visible"] = "Keep on top",
        ["Modo ventana compacta flotante"] = "Compact floating mode",
        ["Cambiar cámara"] = "Switch camera",
        ["Tomar foto (cámara)…"] = "Take photo (camera)…",
        ["Buscar participantes…"] = "Search participants…",
        ["Fijar mensaje"] = "Pin message",
        ["Desfijar mensaje"] = "Unpin message",
        ["Actualizar ahora"] = "Update now",
        ["Más tarde"] = "Later",

        // Block 1 & 2 features (Group calls, call links, favorites, image crop, admin, devices, proxy, contacts, stickers)
        ["Añadir a favoritos"] = "Add to favorites",
        ["Quitar de favoritos"] = "Remove from favorites",
        ["Fijar chat"] = "Pin chat",
        ["Desfijar chat"] = "Unpin chat",
        ["Fijar arriba"] = "Pin to top",
        ["Archivar chat"] = "Archive chat",
        ["Desarchivar chat"] = "Unarchive chat",
        ["Silenciar chat"] = "Mute chat",
        ["Activar notificaciones"] = "Unmute notifications",
        ["Desbloquear contacto"] = "Unblock contact",
        ["Marcar como no leído"] = "Mark as unread",
        ["Vaciar chat…"] = "Clear chat…",
        ["Eliminar chat"] = "Delete chat",
        ["Eliminar chat…"] = "Delete chat…",
        ["Aviso"] = "Notice",
        ["Foto adjunta"] = "Attached photo",
        ["Foto adjunta (editada)"] = "Attached photo (edited)",
        ["Vídeo adjunto"] = "Attached video",
        ["Documento adjunto"] = "Attached document",
        ["Recortar / Girar"] = "Crop / Rotate",
        ["Recortar o girar imagen"] = "Crop or rotate image",
        ["Recortar y girar imagen"] = "Crop & rotate image",
        ["Recortar o girar imagen antes de enviar"] = "Crop or rotate image before sending",
        ["↺ Girar -90°"] = "↺ Rotate -90°",
        ["↻ Girar +90°"] = "↻ Rotate +90°",
        ["Restablecer"] = "Reset",
        ["Libre"] = "Free",
        ["Importar pack"] = "Import pack",
        ["Importar pack de stickers"] = "Import sticker pack",
        ["Importar pack de stickers de Signal"] = "Import Signal sticker pack",
        ["¿Quieres descargar e importar este pack de stickers en ZapWin?"] = "Do you want to download and import this sticker pack into ZapWin?",
        ["Importar pack (.wastickers / .zip / Signal)…"] = "Import sticker pack (.wastickers / .zip / Signal)…",
        ["Enlace de Signal Stickers o ruta de archivo (.wastickers / .zip)"] = "Signal Stickers link or file path (.wastickers / .zip)",
        ["Elegir archivo .wastickers o .zip…"] = "Choose .wastickers or .zip file…",
        ["Compatible con archivos .wastickers, paquetes .zip con imágenes PNG/WebP y enlaces directos de signalstickers.org (signal.art/addstickers)."] = "Supports .wastickers files, .zip archives with PNG/WebP images, and direct signalstickers.org (signal.art/addstickers) links.",
        ["Guardar / editar contacto…"] = "Save / edit contact…",
        ["Guardar nuevo contacto…"] = "Save new contact…",
        ["Abrir chat"] = "Open chat",
        ["Guardar contacto en WhatsApp"] = "Save contact to WhatsApp",
        ["Guardar contacto"] = "Save contact",
        ["Número con prefijo internacional o JID"] = "Phone number with country code or JID",
        ["Ej. +34 612 345 678"] = "e.g. +1 555 123 4567",
        ["Nombre completo del contacto"] = "Contact full name",
        ["Ej. María López"] = "e.g. Jane Doe",
        ["Introduce tanto el número como el nombre del contacto."] = "Please enter both the phone number and the contact name.",
        ["Administración del grupo"] = "Group administration",
        ["Editar nombre"] = "Edit name",
        ["Editar nombre del grupo"] = "Edit group name",
        ["Nombre del grupo"] = "Group name",
        ["Descripción"] = "Description",
        ["Editar descripción…"] = "Edit description…",
        ["Editar descripción del grupo"] = "Edit group description",
        ["Descripción del grupo"] = "Group description",
        ["Añade una descripción para los participantes…"] = "Add a description for group members…",
        ["Cambiar foto…"] = "Change photo…",
        ["Cambiar foto del grupo…"] = "Change group photo…",
        ["Quitar foto"] = "Remove photo",
        ["Quitar foto del grupo"] = "Remove group photo",
        ["Cambiar nombre…"] = "Rename…",
        ["Añadir participante…"] = "Add participant…",
        ["Añadir participantes…"] = "Add participants…",
        ["Añadir participantes al grupo"] = "Add group participants",
        ["Añadir"] = "Add",
        ["Buscar contacto o escribir número (+34…)"] = "Search contact or enter number (+1…)",
        ["Filtra contactos o escribe un teléfono…"] = "Filter contacts or type a phone number…",
        ["Solo admins"] = "Admins only",
        ["Solo admins editan info"] = "Only admins can edit info",
        ["Solo admins envían mensajes"] = "Only admins can send messages",
        ["Enlace de invitación"] = "Invite link",
        ["Abrir chat privado"] = "Open direct chat",
        ["Opciones de participante"] = "Participant options",
        ["Hacer administrador"] = "Make group admin",
        ["Quitar de administrador"] = "Dismiss as admin",
        ["Hacer admin del grupo"] = "Make group admin",
        ["Quitar admin del grupo"] = "Dismiss as group admin",
        ["Expulsar"] = "Remove",
        ["Expulsar del grupo"] = "Remove from group",
        ["Expulsar del grupo…"] = "Remove from group…",
        ["Este participante será eliminado del grupo."] = "This participant will be removed from the group.",
        ["Gestionar participante"] = "Manage participant",
        ["Cuenta y conexión"] = "Account & connection",
        ["Cuenta, perfil y conexión"] = "Account, profile & connection",
        ["Tu perfil de WhatsApp"] = "Your WhatsApp profile",
        ["Tu nombre en WhatsApp"] = "Your WhatsApp name",
        ["Tu nombre visible"] = "Your display name",
        ["Nombre visible (push name)"] = "Display name (push name)",
        ["Tu nombre visible…"] = "Your display name…",
        ["Info (estado)"] = "About (status)",
        ["Info / estado de texto"] = "About / text status",
        ["Ej. Disponible, En el trabajo…"] = "e.g. Available, At work…",
        ["Disponible, En el trabajo…"] = "Available, At work…",
        ["Guardar perfil"] = "Save profile",
        ["Reconectar WhatsApp"] = "Reconnect WhatsApp",
        ["Foto…"] = "Photo…",
        ["Cambiar foto de perfil"] = "Change profile picture",
        ["Dispositivos de audio y vídeo"] = "Audio & video devices",
        ["Selecciona micrófono, altavoz y cámara para llamadas"] = "Choose microphone, speaker, and camera for calls",
        ["Elige qué micrófono, altavoz y cámara utilizar en tus llamadas y videollamadas de WhatsApp."] = "Choose which microphone, speaker, and camera to use for your WhatsApp voice and video calls.",
        ["Actualizar lista"] = "Refresh list",
        ["Actualizar lista de dispositivos"] = "Refresh device list",
        ["Micrófono"] = "Microphone",
        ["Altavoz o auriculares"] = "Speaker or headphones",
        ["Altavoces / auriculares"] = "Speakers / headphones",
        ["Cámara web"] = "Webcam",
        ["Cámara para videollamadas"] = "Video call camera",
        ["Predeterminado del sistema"] = "System default",
        ["Predeterminada del sistema"] = "System default",
        ["Red y servidor proxy"] = "Network & proxy server",
        ["Conecta ZapWin a través de HTTP CONNECT o SOCKS5/5h"] = "Connect ZapWin through HTTP CONNECT or SOCKS5/5h",
        ["Enruta la conexión de WhatsApp y las descargas multimedia a través de un proxy HTTP o SOCKS5."] = "Route WhatsApp connections and media downloads through an HTTP or SOCKS5 proxy.",
        ["URL del proxy (http://, socks5:// o socks5h://)"] = "Proxy URL (http://, socks5:// or socks5h://)",
        ["Ej. socks5://127.0.0.1:1080 o http://usuario:clave@host:8080"] = "e.g. socks5://127.0.0.1:1080 or http://user:pass@host:8080",
        ["Conexión directa (sin proxy)"] = "Direct connection (no proxy)",
        ["Sin proxy (conexión directa)"] = "No proxy (direct connection)",
        ["Aplicar proxy"] = "Apply proxy",
        ["Conexión directa"] = "Direct connection",
        ["Aplicar"] = "Apply",
        ["Quitar"] = "Remove",
        ["Llamadas individuales, grupales y enlaces call.whatsapp.com cifradas E2EE con audio nativo WASAPI."] = "End-to-end encrypted 1:1 calls, group calls, and call.whatsapp.com links with native WASAPI audio.",
        ["Unirse con enlace"] = "Join via link",
        ["Unirse a llamada con enlace"] = "Join call via link",
        ["Unirse ahora"] = "Join now",
        ["Unirse a videollamada de WhatsApp"] = "Join WhatsApp video call",
        ["Unirse a llamada de WhatsApp"] = "Join WhatsApp voice call",
        ["Unirse con vídeo"] = "Join with video",
        ["Unirse con voz"] = "Join with voice",
        ["Abrir en navegador"] = "Open in browser",
        ["Enlace o código de llamada de WhatsApp"] = "WhatsApp call link or code",
        ["https://call.whatsapp.com/video/… o https://call.whatsapp.com/voice/…"] = "https://call.whatsapp.com/video/… or https://call.whatsapp.com/voice/…",
        ["Modo de llamada"] = "Call mode",
        ["Enlace de llamada"] = "Call link",
        ["Llamada grupal"] = "Group call",
        ["Unirse a una llamada con enlace de call.whatsapp.com"] = "Join a call via call.whatsapp.com link",
        ["Cargando mensajes anteriores…"] = "Loading older messages…",
        ["Cargando mensajes del teléfono…"] = "Loading messages from phone…",
        ["Solicitando historial anterior al teléfono…"] = "Requesting older history from phone…",
        ["Solicitar mensajes anteriores al teléfono"] = "Request older messages from phone",
        ["No hay mensajes anteriores disponibles en tu teléfono para este chat."] = "No older messages are available on your phone for this chat.",
        ["El nombre de perfil no puede estar vacío."] = "Profile name cannot be empty.",
        ["Perfil actualizado."] = "Profile updated.",
        ["Perfil actualizado correctamente."] = "Profile updated successfully.",
        ["Perfil de WhatsApp actualizado."] = "WhatsApp profile updated.",
        ["Foto de perfil actualizada."] = "Profile picture updated.",
        ["Tu perfil ya está al día."] = "Your profile is already up to date.",
        ["Conéctate a WhatsApp para editar tu perfil."] = "Connect to WhatsApp to edit your profile.",
        ["Conéctate a WhatsApp para cambiar tu foto de perfil."] = "Connect to WhatsApp to change your profile picture.",
        ["El proxy debe empezar por http://, socks5:// o socks5h:// (ej. socks5://127.0.0.1:1080)."] = "Proxy URL must start with http://, socks5://, or socks5h:// (e.g. socks5://127.0.0.1:1080).",
        ["Proxy desactivado. Reconectando directamente…"] = "Proxy disabled. Reconnecting directly…",
        ["Nombre del grupo actualizado."] = "Group name updated.",
        ["Descripción del grupo actualizada."] = "Group description updated.",
        ["Foto del grupo actualizada."] = "Group photo updated.",
        ["Foto del grupo eliminada."] = "Group photo removed.",
        ["Participante añadido al grupo."] = "Participant added to group.",
        ["Participante actualizado."] = "Participant updated.",
        ["Participantes actualizados."] = "Participants updated.",
        ["Ahora es administrador del grupo."] = "Participant is now a group admin.",
        ["Ya no es administrador del grupo."] = "Participant is no longer a group admin.",
        ["Participante expulsado del grupo."] = "Participant removed from the group.",
        ["Permisos del grupo actualizados."] = "Group permissions updated.",
        ["Introduce un número o contacto válido para añadir al grupo."] = "Enter a valid phone number or contact to add to the group.",
        ["Introduce un nombre para guardar el contacto."] = "Enter a name to save the contact.",
        ["Introduce un número con prefijo internacional o JID válido."] = "Enter a valid phone number with country code or JID.",
        ["Ese número no está registrado en WhatsApp."] = "That phone number is not registered on WhatsApp.",
        ["Importando pack de stickers…"] = "Importing sticker pack…",
        ["Importación de packs disponible al conectar tu cuenta real de WhatsApp."] = "Sticker pack import is available once connected to your WhatsApp account.",
        ["Sincronizado en tiempo real con tu cuenta de WhatsApp."] = "Synced in real time with your WhatsApp account."
    };
}
