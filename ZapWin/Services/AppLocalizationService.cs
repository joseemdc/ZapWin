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
                break;
            case AutoSuggestBox asb:
                if (!string.IsNullOrEmpty(asb.PlaceholderText))
                {
                    ApplyString(asb, OriginalPlaceholder, asb.PlaceholderText, s => asb.PlaceholderText = s);
                }
                break;
            case ToggleSwitch ts:
                if (ts.OnContent is string onStr && !string.IsNullOrEmpty(onStr))
                {
                    ApplyString(ts, OriginalOnContent, onStr, s => ts.OnContent = s);
                }
                if (ts.OffContent is string offStr && !string.IsNullOrEmpty(offStr))
                {
                    ApplyString(ts, OriginalOffContent, offStr, s => ts.OffContent = s);
                }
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
        ["Eliminar chat…"] = "Delete chat…",
        ["Aviso"] = "Notice",
        ["Recortar / Girar"] = "Crop / Rotate",
        ["Recortar o girar imagen"] = "Crop or rotate image",
        ["Importar pack"] = "Import pack",
        ["Importar pack (.wastickers / .zip / Signal)…"] = "Import sticker pack (.wastickers / .zip / Signal)…",
        ["Guardar / editar contacto…"] = "Save / edit contact…",
        ["Administración del grupo"] = "Group administration",
        ["Cambiar foto…"] = "Change photo…",
        ["Quitar foto"] = "Remove photo",
        ["Cambiar nombre…"] = "Rename…",
        ["Editar descripción…"] = "Edit description…",
        ["Añadir participantes…"] = "Add participants…",
        ["Solo admins editan info"] = "Only admins can edit info",
        ["Solo admins envían mensajes"] = "Only admins can send messages",
        ["Hacer administrador"] = "Make group admin",
        ["Quitar de administrador"] = "Dismiss as admin",
        ["Expulsar del grupo"] = "Remove from group",
        ["Gestionar participante"] = "Manage participant",
        ["Cuenta, perfil y conexión"] = "Account, profile & connection",
        ["Tu perfil de WhatsApp"] = "Your WhatsApp profile",
        ["Nombre visible (push name)"] = "Display name (push name)",
        ["Tu nombre visible…"] = "Your display name…",
        ["Info / estado de texto"] = "About / text status",
        ["Disponible, En el trabajo…"] = "Available, At work…",
        ["Guardar perfil"] = "Save profile",
        ["Foto…"] = "Photo…",
        ["Cambiar foto de perfil"] = "Change profile picture",
        ["Dispositivos de audio y vídeo"] = "Audio & video devices",
        ["Selecciona micrófono, altavoz y cámara para llamadas"] = "Choose microphone, speaker, and camera for calls",
        ["Actualizar lista de dispositivos"] = "Refresh device list",
        ["Micrófono"] = "Microphone",
        ["Altavoces / auriculares"] = "Speakers / headphones",
        ["Cámara para videollamadas"] = "Video call camera",
        ["Predeterminado del sistema"] = "System default",
        ["Predeterminada del sistema"] = "System default",
        ["Red y servidor proxy"] = "Network & proxy server",
        ["Conecta ZapWin a través de HTTP CONNECT o SOCKS5/5h"] = "Connect ZapWin through HTTP CONNECT or SOCKS5/5h",
        ["Sin proxy (conexión directa)"] = "No proxy (direct connection)",
        ["Aplicar"] = "Apply",
        ["Quitar"] = "Remove",
        ["Unirse con enlace"] = "Join via link",
        ["Unirse a una llamada con enlace de call.whatsapp.com"] = "Join a call via call.whatsapp.com link"
    };
}
