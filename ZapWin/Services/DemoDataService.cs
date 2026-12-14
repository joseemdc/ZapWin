using System.Text;
using ZapWin.Models;

namespace ZapWin.Services;

public sealed record MockupBundle(
    List<ChatDto> Chats,
    Dictionary<string, List<MessageDto>> Messages,
    List<CallEntryDto> Calls,
    Dictionary<string, string> SenderAvatars,
    string? MeAvatarPath,
    List<StatusUpdateDto> Statuses);

public static class DemoDataService
{
    public const string ChatViajeId = "120363240881122@g.us";
    public const string ChatElenaId = "34611223344@s.whatsapp.net";
    public const string ChatEquipoId = "120363099887766@g.us";
    public const string ChatDavidId = "34655998877@s.whatsapp.net";
    public const string ChatSofiaId = "34699001122@s.whatsapp.net";
    public const string ChatLauraId = "34677112233@s.whatsapp.net";
    public const string ChatPadelId = "120363199554433@g.us";
    public const string ChatFamiliaId = "120363044556677@g.us";
    public const string ChatNotasId = "34600112233@s.whatsapp.net";

    private const string JidMateo = "259961552695475@lid";
    private const string JidCarlos = "281118561534006@lid";
    private const string JidJavi = "224394962030628@lid";
    private const string JidMama = "34612345678@s.whatsapp.net";

    private static string? ResolveMockupAsset(string fileName)
    {
        var path = Path.Combine(AppContext.BaseDirectory, "Assets", "Mockup", fileName);
        return File.Exists(path) ? path : null;
    }

    public static MockupBundle CreateShowcaseBundle()
    {
        var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var (fallbackPhoto, voicePath, pdfPath, mapThumbPath) = EnsureDemoAssets();

        var photoAsturias = ResolveMockupAsset("photo_asturias.jpg") ?? fallbackPhoto;
        var photoCoffee = ResolveMockupAsset("photo_coffee.jpg") ?? fallbackPhoto;
        var avatarElena = ResolveMockupAsset("avatar_elena.jpg");
        var avatarDavid = ResolveMockupAsset("avatar_david.jpg");
        var avatarSofia = ResolveMockupAsset("avatar_sofia.jpg");
        var avatarLaura = ResolveMockupAsset("avatar_laura.jpg");
        var avatarMe = ResolveMockupAsset("avatar_me.jpg");
        var avatarViaje = ResolveMockupAsset("avatar_group_viaje.jpg");

        var senderAvatars = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (!string.IsNullOrEmpty(avatarElena)) senderAvatars[ChatElenaId] = avatarElena;
        if (!string.IsNullOrEmpty(avatarDavid)) senderAvatars[ChatDavidId] = avatarDavid;
        if (!string.IsNullOrEmpty(avatarSofia)) senderAvatars[ChatSofiaId] = avatarSofia;
        if (!string.IsNullOrEmpty(avatarLaura)) senderAvatars[ChatLauraId] = avatarLaura;
        if (!string.IsNullOrEmpty(avatarMe)) senderAvatars["me"] = avatarMe;

        var chats = new List<ChatDto>
        {
            new()
            {
                Id = ChatViajeId,
                Name = "Viaje a Asturias 🏔️",
                IsGroup = true,
                LastMessage = "🎤 Nota de voz (0:14)",
                LastSenderName = "Elena Navarro",
                LastTimestamp = now - 120,
                UnreadCount = 0,
                IsPinned = true,
                AvatarPath = avatarViaje
            },
            new()
            {
                Id = ChatElenaId,
                Name = "Elena Navarro",
                Phone = "+34611223344",
                IsGroup = false,
                LastMessage = "Qué buena pinta tiene el café, en 10 min llego ☕",
                LastTimestamp = now - 310,
                UnreadCount = 2,
                IsPinned = true,
                AvatarPath = avatarElena
            },
            new()
            {
                Id = ChatEquipoId,
                Name = "Equipo ZapWin ⚡",
                IsGroup = true,
                LastMessage = "La barra flotante con blur quedó brutal en Windows 11",
                LastSenderName = "~Carlos",
                LastTimestamp = now - 1140,
                UnreadCount = 0,
                IsMuted = true
            },
            new()
            {
                Id = ChatDavidId,
                Name = "David Ruiz",
                Phone = "+34655998877",
                IsGroup = false,
                LastMessage = "Perfecto, nos vemos a las 19:30 en el estudio",
                LastTimestamp = now - 3420,
                LastFromMe = true,
                LastStatus = "read",
                UnreadCount = 0,
                AvatarPath = avatarDavid
            },
            new()
            {
                Id = ChatLauraId,
                Name = "Laura Gómez",
                Phone = "+34677112233",
                IsGroup = false,
                LastMessage = "¿Te paso las fotos en calidad original luego?",
                LastTimestamp = now - 5100,
                UnreadCount = 1,
                AvatarPath = avatarLaura
            },
            new()
            {
                Id = ChatSofiaId,
                Name = "Sofía Navarro",
                Phone = "+34699001122",
                IsGroup = false,
                LastMessage = "Te dejé los iconos exportados en la carpeta compartida",
                LastTimestamp = now - 10800,
                LastFromMe = true,
                LastStatus = "delivered",
                UnreadCount = 0,
                AvatarPath = avatarSofia
            },
            new()
            {
                Id = ChatPadelId,
                Name = "Pádel Viernes 🎾",
                IsGroup = true,
                LastMessage = "Llevo bote nuevo de pelotas y reservo pista 3",
                LastSenderName = "~Javi",
                LastTimestamp = now - 21600,
                UnreadCount = 0,
                IsMuted = true
            },
            new()
            {
                Id = ChatFamiliaId,
                Name = "Familia 🏡",
                IsGroup = true,
                LastMessage = "¿Quién trae la tarta de queso este domingo?",
                LastSenderName = "Mamá",
                LastTimestamp = now - 86400,
                UnreadCount = 0
            },
            new()
            {
                Id = ChatNotasId,
                Name = "Notas personales",
                Phone = "+34600112233",
                IsGroup = false,
                LastMessage = "Revisar capturas para el README de GitHub",
                LastTimestamp = now - 172800,
                LastFromMe = true,
                LastStatus = "read",
                UnreadCount = 0,
                IsArchived = true
            }
        };

        var asturiasSize = photoAsturias is not null && File.Exists(photoAsturias)
            ? (ulong)new FileInfo(photoAsturias).Length
            : 128_000UL;
        var coffeeSize = photoCoffee is not null && File.Exists(photoCoffee)
            ? (ulong)new FileInfo(photoCoffee).Length
            : 88_000UL;
        var pdfSize = pdfPath is not null && File.Exists(pdfPath)
            ? (ulong)new FileInfo(pdfPath).Length
            : 4_200UL;
        var voiceSize = voicePath is not null && File.Exists(voicePath)
            ? (ulong)new FileInfo(voicePath).Length
            : 448_000UL;

        var messages = new Dictionary<string, List<MessageDto>>
        {
            [ChatViajeId] =
            [
                new()
                {
                    Id = "mock-v1",
                    ChatId = ChatViajeId,
                    Sender = ChatLauraId,
                    SenderName = "Laura Gómez",
                    FromMe = false,
                    Timestamp = now - 3900,
                    Text = "Mirad cómo estaban los Lagos de Covadonga hoy al atardecer 🏔️✨",
                    Kind = "image",
                    MediaPath = photoAsturias,
                    MediaMime = "image/jpeg",
                    MediaFilename = "IMG_2026_Covadonga.jpg",
                    MediaSize = asturiasSize,
                    HasDownloadableMedia = true,
                    Status = "read",
                    IsStarred = true,
                    Reactions =
                    [
                        new() { Emoji = "🔥", Sender = "me", SenderName = "Tú", FromMe = true },
                        new() { Emoji = "🔥", Sender = ChatElenaId, SenderName = "Elena Navarro", FromMe = false },
                        new() { Emoji = "🔥", Sender = ChatDavidId, SenderName = "David Ruiz", FromMe = false },
                        new() { Emoji = "😍", Sender = ChatSofiaId, SenderName = "Sofía Navarro", FromMe = false },
                        new() { Emoji = "😍", Sender = JidMateo, SenderName = "~Mateo", FromMe = false }
                    ]
                },
                new()
                {
                    Id = "mock-v2",
                    ChatId = ChatViajeId,
                    Sender = JidMateo,
                    SenderName = "~Mateo",
                    FromMe = false,
                    Timestamp = now - 3400,
                    Text = "¡Qué espectáculo de sitio! Ya tengo la mochila y las botas listas 😄",
                    Status = "read",
                    Quoted = new QuotedDto
                    {
                        Id = "mock-v1",
                        SenderName = "Laura Gómez",
                        Text = "📷 Mirad cómo estaban los Lagos de Covadonga hoy al atardecer 🏔️✨"
                    }
                },
                new()
                {
                    Id = "mock-v3",
                    ChatId = ChatViajeId,
                    Sender = "me",
                    SenderName = "Tú",
                    FromMe = true,
                    Timestamp = now - 2600,
                    Text = "¡Fotón Laura! Os dejo aquí el *itinerario actualizado* con rutas, horarios y paradas para comer 👇",
                    Status = "read"
                },
                new()
                {
                    Id = "mock-v4",
                    ChatId = ChatViajeId,
                    Sender = "me",
                    SenderName = "Tú",
                    FromMe = true,
                    Timestamp = now - 2550,
                    Text = "Itinerario_Asturias.pdf",
                    Kind = "document",
                    MediaPath = pdfPath,
                    MediaMime = "application/pdf",
                    MediaFilename = "Itinerario_Asturias.pdf",
                    MediaSize = pdfSize,
                    HasDownloadableMedia = true,
                    Status = "read",
                    Reactions =
                    [
                        new() { Emoji = "🙌", Sender = ChatLauraId, SenderName = "Laura Gómez", FromMe = false },
                        new() { Emoji = "👍", Sender = ChatElenaId, SenderName = "Elena Navarro", FromMe = false }
                    ]
                },
                new()
                {
                    Id = "mock-v5",
                    ChatId = ChatViajeId,
                    Sender = ChatSofiaId,
                    SenderName = "Sofía Navarro",
                    FromMe = false,
                    Timestamp = now - 900,
                    Text = "📊 ¿Qué plan preferís el sábado por la mañana?",
                    Kind = "poll",
                    Status = "read",
                    Poll = new PollDto
                    {
                        Question = "¿Qué plan preferís el sábado por la mañana?",
                        AllowMultiple = false,
                        TotalVotes = 6,
                        Options =
                        [
                            new() { Index = 0, Text = "🏔️ Ruta circular por los Lagos", Votes = 3, VotedByMe = true },
                            new() { Index = 1, Text = "🛶 Descenso del Sella en canoa", Votes = 2, VotedByMe = false },
                            new() { Index = 2, Text = "🍏 Sidrería y paseo por Oviedo", Votes = 1, VotedByMe = false }
                        ]
                    }
                },
                new()
                {
                    Id = "mock-v6",
                    ChatId = ChatViajeId,
                    Sender = ChatElenaId,
                    SenderName = "Elena Navarro",
                    FromMe = false,
                    Timestamp = now - 120,
                    Text = "Nota de voz",
                    Kind = "voice",
                    MediaPath = voicePath,
                    MediaMime = "audio/wav",
                    MediaDurationSecs = 14,
                    MediaSize = voiceSize,
                    HasDownloadableMedia = true,
                    Status = "received"
                }
            ],
            [ChatElenaId] =
            [
                new()
                {
                    Id = "mock-e1",
                    ChatId = ChatElenaId,
                    Sender = ChatElenaId,
                    SenderName = "Elena Navarro",
                    FromMe = false,
                    Timestamp = now - 94000,
                    Text = "Estoy ya en la cafetería de al lado de la oficina, pillo mesa junto a la ventana 😊",
                    Kind = "image",
                    MediaPath = photoCoffee,
                    MediaMime = "image/jpeg",
                    MediaFilename = "cafe_tarde.jpg",
                    MediaSize = coffeeSize,
                    HasDownloadableMedia = true,
                    Status = "read",
                    Reactions =
                    [
                        new() { Emoji = "❤️", Sender = "me", SenderName = "Tú", FromMe = true }
                    ]
                },
                new()
                {
                    Id = "mock-e2",
                    ChatId = ChatElenaId,
                    Sender = "me",
                    SenderName = "Tú",
                    FromMe = true,
                    Timestamp = now - 7200,
                    Text = "Te paso el punto exacto del mirador en los Lagos para guardarlo en el GPS:",
                    Status = "read"
                },
                new()
                {
                    Id = "mock-e3",
                    ChatId = ChatElenaId,
                    Sender = "me",
                    SenderName = "Tú",
                    FromMe = true,
                    Timestamp = now - 7150,
                    Text = "📍 Mirador de Entrelagos",
                    Kind = "location",
                    Latitude = 43.2719,
                    Longitude = -4.9858,
                    LocationName = "Mirador de Entrelagos",
                    LocationAddress = "Lagos de Covadonga, Cangas de Onís, Asturias",
                    MediaPath = mapThumbPath,
                    Status = "read",
                    IsStarred = true
                },
                new()
                {
                    Id = "mock-e4",
                    ChatId = ChatElenaId,
                    Sender = ChatElenaId,
                    SenderName = "Elena Navarro",
                    FromMe = false,
                    Timestamp = now - 600,
                    Text = "Por cierto, mira qué guía tan buena de rutas por Picos de Europa: https://www.turismoasturias.es",
                    LinkUrl = "https://www.turismoasturias.es",
                    LinkTitle = "Turismo Asturias · Rutas por Picos de Europa",
                    LinkDescription = "Guía oficial con senderos, miradores, horarios de acceso a los Lagos y recomendaciones.",
                    LinkThumbPath = photoAsturias,
                    Status = "received"
                },
                new()
                {
                    Id = "mock-e5",
                    ChatId = ChatElenaId,
                    Sender = ChatElenaId,
                    SenderName = "Elena Navarro",
                    FromMe = false,
                    Timestamp = now - 310,
                    Text = "Qué buena pinta tiene el café, en 10 min llego ☕",
                    Status = "received"
                }
            ],
            [ChatEquipoId] =
            [
                new()
                {
                    Id = "mock-q1",
                    ChatId = ChatEquipoId,
                    Sender = ChatLauraId,
                    SenderName = "Laura Gómez",
                    FromMe = false,
                    Timestamp = now - 5400,
                    Text = "Acabo de probar la compilación en *Windows 11* con _Acrylic_ y va fluidísima 🚀",
                    Status = "read",
                    Reactions =
                    [
                        new() { Emoji = "🔥", Sender = "me", SenderName = "Tú", FromMe = true },
                        new() { Emoji = "👏", Sender = JidCarlos, SenderName = "~Carlos", FromMe = false }
                    ]
                },
                new()
                {
                    Id = "mock-q2",
                    ChatId = ChatEquipoId,
                    Sender = "me",
                    SenderName = "Tú",
                    FromMe = true,
                    Timestamp = now - 2700,
                    Text = "Genial! Con `cargo build --release` el motor en Rust apenas consume 18 MB de RAM y traduce en local sin salir del PC.",
                    Status = "read",
                    IsEdited = true,
                    IsStarred = true
                },
                new()
                {
                    Id = "mock-q3",
                    ChatId = ChatEquipoId,
                    Sender = JidCarlos,
                    SenderName = "~Carlos",
                    FromMe = false,
                    Timestamp = now - 1140,
                    Text = "\u2068@Elena Navarro\u2069 La barra flotante con blur quedó brutal en Windows 11",
                    Status = "read"
                }
            ],
            [ChatDavidId] =
            [
                new()
                {
                    Id = "mock-d1",
                    ChatId = ChatDavidId,
                    Sender = ChatDavidId,
                    SenderName = "David Ruiz",
                    FromMe = false,
                    Timestamp = now - 5200,
                    Text = "¿Te viene bien pasar hoy por el estudio para revisar los planos?",
                    Status = "read"
                },
                new()
                {
                    Id = "mock-d2",
                    ChatId = ChatDavidId,
                    Sender = "me",
                    SenderName = "Tú",
                    FromMe = true,
                    Timestamp = now - 3420,
                    Text = "Perfecto, nos vemos a las 19:30 en el estudio",
                    Status = "read",
                    Reactions = [new() { Emoji = "👌", Sender = ChatDavidId, SenderName = "David Ruiz", FromMe = false }]
                }
            ],
            [ChatLauraId] =
            [
                new()
                {
                    Id = "mock-l1",
                    ChatId = ChatLauraId,
                    Sender = ChatLauraId,
                    SenderName = "Laura Gómez",
                    FromMe = false,
                    Timestamp = now - 5100,
                    Text = "¿Te paso las fotos en calidad original luego?",
                    Status = "received"
                }
            ],
            [ChatSofiaId] =
            [
                new()
                {
                    Id = "mock-s1",
                    ChatId = ChatSofiaId,
                    Sender = "me",
                    SenderName = "Tú",
                    FromMe = true,
                    Timestamp = now - 10800,
                    Text = "Te dejé los iconos exportados en la carpeta compartida",
                    Status = "delivered"
                }
            ],
            [ChatPadelId] =
            [
                new()
                {
                    Id = "mock-p1",
                    ChatId = ChatPadelId,
                    Sender = JidJavi,
                    SenderName = "~Javi",
                    FromMe = false,
                    Timestamp = now - 21600,
                    Text = "Llevo bote nuevo de pelotas y reservo pista 3",
                    Status = "read"
                }
            ],
            [ChatFamiliaId] =
            [
                new()
                {
                    Id = "mock-f1",
                    ChatId = ChatFamiliaId,
                    Sender = JidMama,
                    SenderName = "Mamá",
                    FromMe = false,
                    Timestamp = now - 86400,
                    Text = "¿Quién trae la tarta de queso este domingo?",
                    Status = "read"
                }
            ],
            [ChatNotasId] =
            [
                new()
                {
                    Id = "mock-n1",
                    ChatId = ChatNotasId,
                    Sender = "me",
                    SenderName = "Tú",
                    FromMe = true,
                    Timestamp = now - 172800,
                    Text = "Revisar capturas para el README de GitHub",
                    Status = "read"
                }
            ]
        };

        var calls = new List<CallEntryDto>
        {
            new()
            {
                Id = "mock-call-1",
                ChatId = ChatElenaId,
                PeerName = "Elena Navarro",
                IsVideo = true,
                IsIncoming = true,
                Outcome = "completed",
                Timestamp = now - 1800,
                DurationSecs = 412
            },
            new()
            {
                Id = "mock-call-2",
                ChatId = ChatDavidId,
                PeerName = "David Ruiz",
                IsVideo = false,
                IsIncoming = true,
                Outcome = "missed",
                Timestamp = now - 9600,
                DurationSecs = 0
            },
            new()
            {
                Id = "mock-call-3",
                ChatId = ChatLauraId,
                PeerName = "Laura Gómez",
                IsVideo = false,
                IsIncoming = false,
                Outcome = "completed",
                Timestamp = now - 43200,
                DurationSecs = 195
            },
            new()
            {
                Id = "mock-call-4",
                ChatId = ChatSofiaId,
                PeerName = "Sofía Navarro",
                IsVideo = true,
                IsIncoming = false,
                Outcome = "completed",
                Timestamp = now - 95000,
                DurationSecs = 264
            }
        };

        var statuses = new List<StatusUpdateDto>
        {
            new()
            {
                Id = "mock-st-1",
                SenderJid = ChatLauraId,
                SenderName = "Laura Gómez",
                FromMe = false,
                Timestamp = now - 2100,
                Kind = "image",
                Text = "Atardecer inolvidable en los Lagos de Covadonga 🏔️✨",
                MediaPath = photoAsturias,
                MediaMime = "image/jpeg",
                IsViewed = false
            },
            new()
            {
                Id = "mock-st-2",
                SenderJid = ChatElenaId,
                SenderName = "Elena Navarro",
                FromMe = false,
                Timestamp = now - 5400,
                Kind = "image",
                Text = "Café y puesta a punto antes del viaje ☕💻",
                MediaPath = photoCoffee,
                MediaMime = "image/jpeg",
                IsViewed = false
            },
            new()
            {
                Id = "mock-st-3",
                SenderJid = ChatDavidId,
                SenderName = "David Ruiz",
                FromMe = false,
                Timestamp = now - 14400,
                Kind = "text",
                Text = "Fin de semana desconectando por el norte 🌲",
                BackgroundArgb = 0xFF005C4B,
                IsViewed = true
            }
        };

        return new MockupBundle(chats, messages, calls, senderAvatars, avatarMe, statuses);
    }

    public static (List<ChatDto> Chats, Dictionary<string, List<MessageDto>> Messages, List<CallEntryDto> Calls) CreateDataset()
    {
        var bundle = CreateShowcaseBundle();
        return (bundle.Chats, bundle.Messages, bundle.Calls);
    }

    public static (string Description, List<GroupMemberDto> Members) CreateMockupGroupInfo(string chatId)
    {
        if (string.Equals(chatId, ChatViajeId, StringComparison.OrdinalIgnoreCase))
        {
            return (
                "Organización del viaje a Picos de Europa y Asturias 🏔️ · Rutas, coches, alojamiento y sidrerías.",
                [
                    new() { Jid = "me", Name = "Tú", IsAdmin = true },
                    new() { Jid = ChatLauraId, Name = "Laura Gómez", IsAdmin = true },
                    new() { Jid = ChatElenaId, Name = "Elena Navarro", IsAdmin = false },
                    new() { Jid = ChatSofiaId, Name = "Sofía Navarro", IsAdmin = false },
                    new() { Jid = ChatDavidId, Name = "David Ruiz", IsAdmin = false },
                    new() { Jid = JidMateo, Name = "~Mateo", IsAdmin = false }
                ]);
        }

        if (string.Equals(chatId, ChatEquipoId, StringComparison.OrdinalIgnoreCase))
        {
            return (
                "Desarrollo de ZapWin · WinUI 3 + Windows App SDK + motor nativo en Rust.",
                [
                    new() { Jid = "me", Name = "Tú", IsAdmin = true },
                    new() { Jid = ChatLauraId, Name = "Laura Gómez", IsAdmin = false },
                    new() { Jid = ChatElenaId, Name = "Elena Navarro", IsAdmin = false },
                    new() { Jid = JidCarlos, Name = "~Carlos", IsAdmin = false }
                ]);
        }

        return (
            "Grupo de WhatsApp",
            [
                new() { Jid = "me", Name = "Tú", IsAdmin = true },
                new() { Jid = ChatElenaId, Name = "Elena Navarro", IsAdmin = false },
                new() { Jid = ChatDavidId, Name = "David Ruiz", IsAdmin = false }
            ]);
    }

    public static string CreateMockupContactAbout(string chatId) => chatId switch
    {
        ChatElenaId => "Diseño, café y escapadas a la montaña ☕🏔️",
        ChatDavidId => "En el estudio · Disponible por las tardes",
        ChatLauraId => "Fotografía y viajes 📷✨",
        ChatSofiaId => "UI/UX & Fluent Design",
        _ => "Disponible"
    };

    public static (List<CommunityDto> Communities, List<ChannelDto> Channels, Dictionary<string, List<MessageDto>> ChannelMessages) CreateCommunitiesAndChannelsDemo()
    {
        var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var photoAsturias = ResolveMockupAsset("photo_asturias.jpg");
        var avatarViaje = ResolveMockupAsset("avatar_group_viaje.jpg");

        var communities = new List<CommunityDto>
        {
            new()
            {
                Id = "120363099000001@g.us",
                Name = "Senderismo & Montaña España",
                Description = "Comunidad de rutas de montaña, escapadas de fin de semana y fotografía de naturaleza.",
                ParticipantCount = 142,
                AvatarPath = avatarViaje,
                Subgroups =
                [
                    new() { Id = "120363099000002@g.us", Name = "Avisos", ParticipantCount = 142, IsAnnouncement = true, IsGeneral = false },
                    new() { Id = ChatViajeId, Name = "Viaje a Asturias 🏔️", ParticipantCount = 6, IsAnnouncement = false, IsGeneral = true, AvatarPath = avatarViaje },
                    new() { Id = "120363099000003@g.us", Name = "Fotografía y equipo", ParticipantCount = 64, IsAnnouncement = false, IsGeneral = false }
                ]
            },
            new()
            {
                Id = "120363044000001@g.us",
                Name = "Comunidad Windows & Rust Dev",
                Description = "Diseño Fluent, WinUI 3, Windows App SDK y motores nativos en Rust.",
                ParticipantCount = 89,
                Subgroups =
                [
                    new() { Id = "120363044000002@g.us", Name = "Anuncios y lanzamientos", ParticipantCount = 89, IsAnnouncement = true, IsGeneral = false },
                    new() { Id = ChatEquipoId, Name = "Equipo ZapWin ⚡", ParticipantCount = 14, IsAnnouncement = false, IsGeneral = true }
                ]
            }
        };

        var channels = new List<ChannelDto>
        {
            new()
            {
                Id = "120363111222333@newsletter",
                Name = "Novedades ZapWin",
                Description = "Actualizaciones oficiales del cliente nativo WinUI 3 + whatsapp-rust.",
                SubscriberCount = 18400,
                AvatarPath = avatarViaje
            },
            new()
            {
                Id = "120363444555666@newsletter",
                Name = "Windows Developer",
                Description = "Noticias sobre Windows App SDK, WinUI 3, Acrylic/Mica y rendimiento nativo.",
                SubscriberCount = 245000
            }
        };

        var channelMsgs = new Dictionary<string, List<MessageDto>>
        {
            ["120363111222333@newsletter"] =
            [
                new()
                {
                    Id = "ch-1",
                    ChatId = "120363111222333@newsletter",
                    Sender = "120363111222333@newsletter",
                    SenderName = "Novedades ZapWin",
                    FromMe = false,
                    Timestamp = now - 7200,
                    Text = "🚀 Nueva versión disponible: búsqueda global en chats y mensajes, traducción local con IA offline, blur flotante sin grano y modo Acrylic personalizable.",
                    Kind = photoAsturias is not null ? "image" : "text",
                    MediaPath = photoAsturias,
                    MediaMime = photoAsturias is not null ? "image/jpeg" : null,
                    Status = "received",
                    Reactions =
                    [
                        new() { Emoji = "🔥", Sender = "ch_1", FromMe = false },
                        new() { Emoji = "🔥", Sender = "ch_2", FromMe = false },
                        new() { Emoji = "❤️", Sender = "ch_3", FromMe = false }
                    ]
                },
                new()
                {
                    Id = "ch-2",
                    ChatId = "120363111222333@newsletter",
                    Sender = "120363111222333@newsletter",
                    SenderName = "Novedades ZapWin",
                    FromMe = false,
                    Timestamp = now - 1800,
                    Text = "📊 ¿Qué material de ventana prefieres en Windows 11?",
                    Kind = "poll",
                    Status = "received",
                    Poll = new PollDto
                    {
                        Question = "¿Qué material de ventana prefieres en Windows 11?",
                        AllowMultiple = false,
                        TotalVotes = 412,
                        Options =
                        [
                            new() { Index = 0, Text = "Mica (nativo de Windows 11)", Votes = 198, VotedByMe = false },
                            new() { Index = 1, Text = "Acrylic translúcido con opacidad ajustable", Votes = 176, VotedByMe = true },
                            new() { Index = 2, Text = "Mica Alt", Votes = 38, VotedByMe = false }
                        ]
                    }
                }
            ],
            ["120363444555666@newsletter"] =
            [
                new()
                {
                    Id = "ch-3",
                    ChatId = "120363444555666@newsletter",
                    Sender = "120363444555666@newsletter",
                    SenderName = "Windows Developer",
                    FromMe = false,
                    Timestamp = now - 14400,
                    Text = "Windows App SDK 2.7 + WinUI 3: renderizado nativo, bajo consumo de memoria y experiencia 100% integrada con Windows 11.",
                    Kind = "text",
                    Status = "received"
                }
            ]
        };

        return (communities, channels, channelMsgs);
    }

    public static List<(string Name, string FilePath)> EnsureStickerPack()
    {
        var result = new List<(string, string)>();
        try
        {
            var dir = Path.Combine(Path.GetTempPath(), "ZapWinDemoAssets", "stickers");
            Directory.CreateDirectory(dir);
            var defs = new (string File, string Label, System.Drawing.Color Bg, string Text)[]
            {
                ("sticker_ok.png", "¡Genial!", System.Drawing.Color.FromArgb(0, 168, 132), "OK!"),
                ("sticker_fire.png", "Brutal", System.Drawing.Color.FromArgb(224, 92, 36), "TOP"),
                ("sticker_love.png", "Gracias", System.Drawing.Color.FromArgb(214, 51, 108), "THX"),
                ("sticker_dev.png", "Ship it", System.Drawing.Color.FromArgb(0, 120, 212), "DEV"),
                ("sticker_gg.png", "GG", System.Drawing.Color.FromArgb(124, 77, 255), "GG!"),
                ("sticker_zap.png", "ZapWin", System.Drawing.Color.FromArgb(16, 124, 16), "ZAP")
            };

            foreach (var (file, label, bg, text) in defs)
            {
                var path = Path.Combine(dir, file);
                if (!File.Exists(path))
                {
                    using var bmp = new System.Drawing.Bitmap(192, 192);
                    using var g = System.Drawing.Graphics.FromImage(bmp);
                    g.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
                    g.Clear(System.Drawing.Color.Transparent);
                    using var brush = new System.Drawing.SolidBrush(bg);
                    g.FillEllipse(brush, 12, 12, 168, 168);
                    using var ringPen = new System.Drawing.Pen(System.Drawing.Color.FromArgb(210, 255, 255, 255), 6);
                    g.DrawEllipse(ringPen, 20, 20, 152, 152);
                    using var font = new System.Drawing.Font("Segoe UI", 34, System.Drawing.FontStyle.Bold);
                    var size = g.MeasureString(text, font);
                    g.DrawString(text, font, System.Drawing.Brushes.White, (192 - size.Width) / 2f, (192 - size.Height) / 2f);
                    bmp.Save(path, System.Drawing.Imaging.ImageFormat.Png);
                }
                result.Add((label, path));
            }
        }
        catch
        {
        }
        return result;
    }

    private static (string? PhotoPath, string? VoicePath, string? PdfPath, string? MapThumbPath) EnsureDemoAssets()
    {
        try
        {
            var dir = Path.Combine(Path.GetTempPath(), "ZapWinMockupAssets");
            Directory.CreateDirectory(dir);

            var photoPath = Path.Combine(dir, "vista_fluent_fallback.png");
            if (!File.Exists(photoPath))
            {
                GenerateSamplePng(photoPath, 480, 280);
            }

            var voicePath = Path.Combine(dir, "nota_voz_asturias.wav");
            if (!File.Exists(voicePath))
            {
                GenerateSampleWav(voicePath, 14);
            }

            var pdfPath = Path.Combine(dir, "Itinerario_Asturias.pdf");
            GenerateSamplePdf(pdfPath);

            var mapThumbPath = Path.Combine(dir, "mapa_covadonga.png");
            if (!File.Exists(mapThumbPath))
            {
                GenerateSampleMapPng(mapThumbPath, 420, 220);
            }

            return (photoPath, voicePath, pdfPath, mapThumbPath);
        }
        catch
        {
            return (null, null, null, null);
        }
    }

    /// <summary>
    /// Writes a clean, valid single-page PDF 1.4 document using WinAnsiEncoding so Spanish
    /// accents and middle dots render crisply in Windows.Data.Pdf first-page previews.
    /// </summary>
    private static void GenerateSamplePdf(string path)
    {
        var streamLines = new StringBuilder();
        // Clean header banner
        streamLines.AppendLine("0.00 0.48 0.38 rg");
        streamLines.AppendLine("0 740 595 102 re f");
        streamLines.AppendLine("1 1 1 rg");
        streamLines.AppendLine("BT /F2 23 Tf 44 795 Td (Itinerario · Viaje a Asturias 2026) Tj ET");
        streamLines.AppendLine("BT /F1 12 Tf 44 768 Td (Picos de Europa · Lagos de Covadonga · Ribadesella · Oviedo) Tj ET");

        // Divider + body sections
        streamLines.AppendLine("0.12 0.16 0.20 rg");
        streamLines.AppendLine("BT /F2 15 Tf 44 695 Td (Viernes · Llegada y cena en Cangas de Onís) Tj ET");
        streamLines.AppendLine("0.32 0.38 0.42 rg");
        streamLines.AppendLine("BT /F1 11.5 Tf 56 672 Td (- 18:30 Check-in casa rural cerca del Puente Romano) Tj ET");
        streamLines.AppendLine("BT /F1 11.5 Tf 56 652 Td (- 21:00 Cena en sidrería local y organización de mochilas) Tj ET");

        streamLines.AppendLine("0.12 0.16 0.20 rg");
        streamLines.AppendLine("BT /F2 15 Tf 44 608 Td (Sábado · Lagos de Covadonga y Mirador de Entrelagos) Tj ET");
        streamLines.AppendLine("0.32 0.38 0.42 rg");
        streamLines.AppendLine("BT /F1 11.5 Tf 56 585 Td (- 08:45 Subida temprana a los Lagos Enol y Ercina) Tj ET");
        streamLines.AppendLine("BT /F1 11.5 Tf 56 565 Td (- 10:00 Ruta circular PR-PNPE 2 \\(7,5 km · nivel fácil\\)) Tj ET");
        streamLines.AppendLine("BT /F1 11.5 Tf 56 545 Td (- 14:30 Comida típica: fabada, cachopo y arroz con leche) Tj ET");
        streamLines.AppendLine("BT /F1 11.5 Tf 56 525 Td (- 18:00 Parada fotográfica en la Basílica de Covadonga) Tj ET");

        streamLines.AppendLine("0.12 0.16 0.20 rg");
        streamLines.AppendLine("BT /F2 15 Tf 44 480 Td (Domingo · Descenso del Sella y regreso) Tj ET");
        streamLines.AppendLine("0.32 0.38 0.42 rg");
        streamLines.AppendLine("BT /F1 11.5 Tf 56 457 Td (- 10:30 Canoas desde Arriondas hasta Toraño) Tj ET");
        streamLines.AppendLine("BT /F1 11.5 Tf 56 437 Td (- 16:30 Café en Ribadesella y vuelta a casa) Tj ET");

        // Highlight box
        streamLines.AppendLine("0.93 0.98 0.96 rg");
        streamLines.AppendLine("44 335 507 72 re f");
        streamLines.AppendLine("0.00 0.56 0.44 rg");
        streamLines.AppendLine("44 335 5 72 re f");
        streamLines.AppendLine("0.05 0.35 0.28 rg");
        streamLines.AppendLine("BT /F2 12 Tf 62 382 Td (Checklist imprescindible) Tj ET");
        streamLines.AppendLine("0.20 0.28 0.30 rg");
        streamLines.AppendLine("BT /F1 11 Tf 62 360 Td (Botas de montaña, chubasquero ligero, batería externa y agua 1,5L.) Tj ET");

        var contentBytes = Encoding.Latin1.GetBytes(streamLines.ToString());
        var objs = new List<byte[]>
        {
            Encoding.ASCII.GetBytes("1 0 obj\n<< /Type /Catalog /Pages 2 0 R >>\nendobj\n"),
            Encoding.ASCII.GetBytes("2 0 obj\n<< /Type /Pages /Kids [3 0 R] /Count 1 >>\nendobj\n"),
            Encoding.ASCII.GetBytes("3 0 obj\n<< /Type /Page /Parent 2 0 R /MediaBox [0 0 595 842] /Resources << /Font << /F1 4 0 R /F2 5 0 R >> >> /Contents 6 0 R >>\nendobj\n"),
            Encoding.ASCII.GetBytes("4 0 obj\n<< /Type /Font /Subtype /Type1 /BaseFont /Helvetica /Encoding /WinAnsiEncoding >>\nendobj\n"),
            Encoding.ASCII.GetBytes("5 0 obj\n<< /Type /Font /Subtype /Type1 /BaseFont /Helvetica-Bold /Encoding /WinAnsiEncoding >>\nendobj\n"),
            CombineBytes(
                Encoding.ASCII.GetBytes($"6 0 obj\n<< /Length {contentBytes.Length} >>\nstream\n"),
                contentBytes,
                Encoding.ASCII.GetBytes("endstream\nendobj\n"))
        };

        using var ms = new MemoryStream();
        void WriteAscii(string s) => ms.Write(Encoding.ASCII.GetBytes(s));
        WriteAscii("%PDF-1.4\n");
        var offsets = new List<long> { 0 };
        foreach (var obj in objs)
        {
            offsets.Add(ms.Position);
            ms.Write(obj);
        }
        long xrefPos = ms.Position;
        WriteAscii($"xref\n0 {objs.Count + 1}\n");
        WriteAscii("0000000000 65535 f \n");
        for (int i = 1; i <= objs.Count; i++)
        {
            WriteAscii($"{offsets[i]:D10} 00000 n \n");
        }
        WriteAscii($"trailer\n<< /Size {objs.Count + 1} /Root 1 0 R >>\nstartxref\n{xrefPos}\n%%EOF\n");
        File.WriteAllBytes(path, ms.ToArray());
    }

    private static byte[] CombineBytes(params byte[][] arrays)
    {
        int total = 0;
        foreach (var a in arrays) total += a.Length;
        var res = new byte[total];
        int offset = 0;
        foreach (var a in arrays)
        {
            Buffer.BlockCopy(a, 0, res, offset, a.Length);
            offset += a.Length;
        }
        return res;
    }

    private static void GenerateSampleMapPng(string path, int width, int height)
    {
        using var bmp = new System.Drawing.Bitmap(width, height);
        using var g = System.Drawing.Graphics.FromImage(bmp);
        g.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
        g.Clear(System.Drawing.Color.FromArgb(232, 240, 234));

        // Stylized topographic alpine lake + mountain road map
        using var parkBrush = new System.Drawing.SolidBrush(System.Drawing.Color.FromArgb(201, 228, 206));
        g.FillEllipse(parkBrush, -40, 20, 260, 190);
        g.FillEllipse(parkBrush, 190, -30, 280, 210);

        using var lakeBrush = new System.Drawing.SolidBrush(System.Drawing.Color.FromArgb(148, 204, 238));
        g.FillEllipse(lakeBrush, 128, 62, 118, 66);
        g.FillEllipse(lakeBrush, 242, 108, 86, 48);

        using var contourPen = new System.Drawing.Pen(System.Drawing.Color.FromArgb(65, 110, 145, 118), 1.5f);
        for (int i = 0; i < 6; i++)
        {
            g.DrawArc(contourPen, 20 + i * 24, 14 + i * 10, 340 - i * 32, 180 - i * 14, 15, 160);
        }

        using var roadOutline = new System.Drawing.Pen(System.Drawing.Color.FromArgb(210, 180, 125), 9f);
        using var roadInner = new System.Drawing.Pen(System.Drawing.Color.FromArgb(255, 242, 196), 5.5f);
        var pts = new System.Drawing.PointF[]
        {
            new(0, 185), new(95, 152), new(185, 126), new(258, 92), new(345, 58), new(width, 32)
        };
        g.DrawCurve(roadOutline, pts);
        g.DrawCurve(roadInner, pts);

        using var labelFont = new System.Drawing.Font("Segoe UI", 9.5f, System.Drawing.FontStyle.Bold);
        using var labelBrush = new System.Drawing.SolidBrush(System.Drawing.Color.FromArgb(55, 86, 102));
        g.DrawString("Lago Enol", labelFont, labelBrush, 152, 84);
        g.DrawString("CO-4", labelFont, new System.Drawing.SolidBrush(System.Drawing.Color.FromArgb(120, 95, 45)), 310, 46);

        bmp.Save(path, System.Drawing.Imaging.ImageFormat.Png);
    }

    private static void GenerateSamplePng(string path, int width, int height)
    {
        using var bmp = new System.Drawing.Bitmap(width, height);
        for (int y = 0; y < height; y++)
        {
            double ny = (double)y / height;
            for (int x = 0; x < width; x++)
            {
                double nx = (double)x / width;
                double wave = Math.Sin(nx * Math.PI * 3.0 + ny * 2.0) * 16.0;
                int r = Math.Clamp((int)(12 + nx * 24 + wave * 0.4), 0, 255);
                int g = Math.Clamp((int)(92 + (1 - ny) * 84 + wave), 0, 255);
                int b = Math.Clamp((int)(82 + nx * 56 + ny * 32), 0, 255);
                bmp.SetPixel(x, y, System.Drawing.Color.FromArgb(255, r, g, b));
            }
        }
        bmp.Save(path, System.Drawing.Imaging.ImageFormat.Png);
    }

    private static void GenerateSampleWav(string path, int durationSeconds)
    {
        const int sampleRate = 16000;
        const short channels = 1;
        const short bitsPerSample = 16;
        int totalSamples = sampleRate * durationSeconds;
        int dataSize = totalSamples * channels * (bitsPerSample / 8);

        using var fs = new FileStream(path, FileMode.Create, FileAccess.Write);
        using var bw = new BinaryWriter(fs);

        bw.Write(Encoding.ASCII.GetBytes("RIFF"));
        bw.Write(36 + dataSize);
        bw.Write(Encoding.ASCII.GetBytes("WAVE"));
        bw.Write(Encoding.ASCII.GetBytes("fmt "));
        bw.Write(16);
        bw.Write((short)1);
        bw.Write(channels);
        bw.Write(sampleRate);
        bw.Write(sampleRate * channels * (bitsPerSample / 8));
        bw.Write((short)(channels * (bitsPerSample / 8)));
        bw.Write(bitsPerSample);
        bw.Write(Encoding.ASCII.GetBytes("data"));
        bw.Write(dataSize);

        double[] freqs = [440.0, 523.25, 659.25, 587.33, 659.25, 783.99, 659.25, 523.25];
        for (int i = 0; i < totalSamples; i++)
        {
            double t = (double)i / sampleRate;
            int noteIdx = (int)(t * 1.2) % freqs.Length;
            double localT = (t * 1.2) - Math.Floor(t * 1.2);
            double env = Math.Exp(-localT * 3.2) * Math.Min(localT * 28.0, 1.0);
            double sample = Math.Sin(2.0 * Math.PI * freqs[noteIdx] * t) * 0.22 * env;
            bw.Write((short)(sample * short.MaxValue));
        }
    }
}
