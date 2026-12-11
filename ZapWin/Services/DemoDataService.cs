using System.Text;
using ZapWin.Models;

namespace ZapWin.Services;

public static class DemoDataService
{
    public static (List<ChatDto> Chats, Dictionary<string, List<MessageDto>> Messages, List<CallEntryDto> Calls) CreateDataset()
    {
        var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var (demoPhotoPath, demoVoicePath, demoDocPath) = EnsureDemoAssets();

        var chats = new List<ChatDto>
        {
            new()
            {
                Id = "34611223344@s.whatsapp.net",
                Name = "Elena Martínez",
                IsGroup = false,
                LastMessage = "🎤 Nota de voz (0:04)",
                LastTimestamp = now - 90,
                UnreadCount = 2,
                IsPinned = true
            },
            new()
            {
                Id = "120363099887766@g.us",
                Name = "Equipo ZapWin · Dev",
                IsGroup = true,
                LastMessage = "📄 ZapWin_Fase2_Resumen.txt",
                LastTimestamp = now - 420,
                UnreadCount = 4,
                IsPinned = true
            },
            new()
            {
                Id = "34655998877@s.whatsapp.net",
                Name = "David Ruiz",
                IsGroup = false,
                LastMessage = "Perfecto, nos vemos a las 19:30 en el estudio",
                LastTimestamp = now - 3600,
                LastFromMe = true,
                LastStatus = "read",
                UnreadCount = 0
            },
            new()
            {
                Id = "120363044556677@g.us",
                Name = "Familia 🏡",
                IsGroup = true,
                LastMessage = "Mamá: ¿Quién trae el postre este domingo?",
                LastTimestamp = now - 9200,
                UnreadCount = 1
            },
            new()
            {
                Id = "34699001122@s.whatsapp.net",
                Name = "Sofía Navarro",
                IsGroup = false,
                LastMessage = "Te pasé las capturas del tema oscuro con Mica",
                LastTimestamp = now - 86400,
                LastFromMe = true,
                LastStatus = "delivered",
                UnreadCount = 0
            },
            new()
            {
                Id = "34600112233@s.whatsapp.net",
                Name = "Notas personales",
                IsGroup = false,
                LastMessage = "Recordatorio: revisar empaquetado MSIX",
                LastTimestamp = now - 172800,
                UnreadCount = 0,
                IsArchived = true
            }
        };

        var messages = new Dictionary<string, List<MessageDto>>
        {
            ["34611223344@s.whatsapp.net"] =
            [
                new()
                {
                    Id = "demo-e1",
                    ChatId = "34611223344@s.whatsapp.net",
                    Sender = "34611223344@s.whatsapp.net",
                    SenderName = "Elena Martínez",
                    FromMe = false,
                    Timestamp = now - 90000,
                    Text = "¡Hola! He visto que estás portando *ZapFast* (https://github.com/crmne/zapfast) a WinUI 3 con _Windows App SDK_.",
                    Status = "read"
                },
                new()
                {
                    Id = "demo-e2",
                    ChatId = "34611223344@s.whatsapp.net",
                    Sender = "me",
                    SenderName = "Tú",
                    FromMe = true,
                    Timestamp = now - 1500,
                    Text = "¡Sí! Interfaz *100% nativa* en WinUI 3 con _Mica_ y motor en Rust `whatsapp-rust`.",
                    Status = "read",
                    IsStarred = true,
                    Reactions = [new() { Emoji = "🔥", Sender = "34611223344@s.whatsapp.net", FromMe = false }]
                },
                new()
                {
                    Id = "demo-e3",
                    ChatId = "34611223344@s.whatsapp.net",
                    Sender = "34611223344@s.whatsapp.net",
                    SenderName = "Elena Martínez",
                    FromMe = false,
                    Timestamp = now - 480,
                    Text = "Mira qué limpia queda la vista previa inline de imágenes con esquinas redondeadas 👇",
                    Kind = "image",
                    MediaPath = demoPhotoPath,
                    MediaMime = "image/png",
                    MediaFilename = "vista_fluent_demo.png",
                    MediaSize = demoPhotoPath is not null && File.Exists(demoPhotoPath) ? (ulong)new FileInfo(demoPhotoPath).Length : 24500UL,
                    HasDownloadableMedia = true,
                    Status = "read"
                },
                new()
                {
                    Id = "demo-e4",
                    ChatId = "34611223344@s.whatsapp.net",
                    Sender = "34611223344@s.whatsapp.net",
                    SenderName = "Elena Martínez",
                    FromMe = false,
                    Timestamp = now - 90,
                    Text = "Nota de voz",
                    Kind = "voice",
                    MediaPath = demoVoicePath,
                    MediaMime = "audio/wav",
                    MediaDurationSecs = 4,
                    MediaSize = demoVoicePath is not null && File.Exists(demoVoicePath) ? (ulong)new FileInfo(demoVoicePath).Length : 64000UL,
                    HasDownloadableMedia = true,
                    Status = "received"
                }
            ],
            ["120363099887766@g.us"] =
            [
                new()
                {
                    Id = "demo-g1",
                    ChatId = "120363099887766@g.us",
                    Sender = "34677112233@s.whatsapp.net",
                    SenderName = "Laura Gómez",
                    FromMe = false,
                    Timestamp = now - 4200,
                    Text = "Ya están integradas las skills oficiales de Microsoft WinUI 3 y WinApp CLI.",
                    Status = "read",
                    IsStarred = true,
                    Reactions =
                    [
                        new() { Emoji = "👍", Sender = "me", FromMe = true },
                        new() { Emoji = "🚀", Sender = "34688112233@s.whatsapp.net", FromMe = false }
                    ]
                },
                new()
                {
                    Id = "demo-g2",
                    ChatId = "120363099887766@g.us",
                    Sender = "me",
                    SenderName = "Tú",
                    FromMe = true,
                    Timestamp = now - 2100,
                    Text = "En Fase 2 ya tenemos fotos inline con lightbox, notas de voz reproducibles, documentos, búsqueda de mensajes, edición/borrado, bandeja del sistema y badge en la barra de tareas.",
                    Status = "delivered",
                    IsEdited = true
                },
                new()
                {
                    Id = "demo-g3",
                    ChatId = "120363099887766@g.us",
                    Sender = "34688112233@s.whatsapp.net",
                    SenderName = "Carlos Vega",
                    FromMe = false,
                    Timestamp = now - 420,
                    Text = "Aquí va el resumen técnico de Fase 2:",
                    Kind = "document",
                    MediaPath = demoDocPath,
                    MediaMime = "text/plain",
                    MediaFilename = "ZapWin_Fase2_Resumen.txt",
                    MediaSize = demoDocPath is not null && File.Exists(demoDocPath) ? (ulong)new FileInfo(demoDocPath).Length : 1024UL,
                    HasDownloadableMedia = true,
                    Status = "received"
                },
                new()
                {
                    Id = "demo-g4",
                    ChatId = "120363099887766@g.us",
                    Sender = "34677112233@s.whatsapp.net",
                    SenderName = "Laura Gómez",
                    FromMe = false,
                    Timestamp = now - 180,
                    Text = "📊 ¿Qué te gusta más de ZapWin Fase 3?",
                    Kind = "poll",
                    Status = "received",
                    Poll = new PollDto
                    {
                        Question = "¿Qué te gusta más de ZapWin Fase 3?",
                        AllowMultiple = true,
                        TotalVotes = 5,
                        Options =
                        [
                            new() { Index = 0, Text = "🎤 Notas de voz desde micrófono", Votes = 2, VotedByMe = false },
                            new() { Index = 1, Text = "📊 Encuestas interactivas", Votes = 2, VotedByMe = true },
                            new() { Index = 2, Text = "🔒 Bloqueo PIN y multi-cuenta", Votes = 1, VotedByMe = false }
                        ]
                    }
                }
            ],
            ["34655998877@s.whatsapp.net"] =
            [
                new()
                {
                    Id = "demo-d1",
                    ChatId = "34655998877@s.whatsapp.net",
                    Sender = "me",
                    SenderName = "Tú",
                    FromMe = true,
                    Timestamp = now - 5000,
                    Text = "¿Te viene bien quedar hoy a las 19:30?",
                    Status = "read"
                },
                new()
                {
                    Id = "demo-d2",
                    ChatId = "34655998877@s.whatsapp.net",
                    Sender = "34655998877@s.whatsapp.net",
                    SenderName = "David Ruiz",
                    FromMe = false,
                    Timestamp = now - 3600,
                    Text = "Perfecto, nos vemos a las 19:30 en el estudio",
                    Status = "read",
                    Reactions = [new() { Emoji = "👌", Sender = "me", FromMe = true }]
                }
            ],
            ["120363044556677@g.us"] =
            [
                new()
                {
                    Id = "demo-f1",
                    ChatId = "120363044556677@g.us",
                    Sender = "34612345678@s.whatsapp.net",
                    SenderName = "Mamá",
                    FromMe = false,
                    Timestamp = now - 9200,
                    Text = "¿Quién trae el postre este domingo?",
                    Status = "received"
                }
            ],
            ["34699001122@s.whatsapp.net"] =
            [
                new()
                {
                    Id = "demo-s1",
                    ChatId = "34699001122@s.whatsapp.net",
                    Sender = "34699001122@s.whatsapp.net",
                    SenderName = "Sofía Navarro",
                    FromMe = false,
                    Timestamp = now - 86400,
                    Text = "Te pasé las capturas del tema oscuro con Mica",
                    Status = "read"
                }
            ],
            ["34600112233@s.whatsapp.net"] =
            [
                new()
                {
                    Id = "demo-n1",
                    ChatId = "34600112233@s.whatsapp.net",
                    Sender = "me",
                    SenderName = "Tú",
                    FromMe = true,
                    Timestamp = now - 172800,
                    Text = "Recordatorio: revisar empaquetado MSIX",
                    Status = "read"
                }
            ]
        };

        var calls = new List<CallEntryDto>
        {
            new()
            {
                Id = "demo-call-1",
                ChatId = "34611223344@s.whatsapp.net",
                PeerName = "Elena Martínez",
                IsVideo = false,
                IsIncoming = true,
                Outcome = "completed",
                Timestamp = now - 1400,
                DurationSecs = 312
            },
            new()
            {
                Id = "demo-call-2",
                ChatId = "34655998877@s.whatsapp.net",
                PeerName = "David Ruiz",
                IsVideo = false,
                IsIncoming = true,
                Outcome = "missed",
                Timestamp = now - 7200,
                DurationSecs = 0
            },
            new()
            {
                Id = "demo-call-3",
                ChatId = "34699001122@s.whatsapp.net",
                PeerName = "Sofía Navarro",
                IsVideo = false,
                IsIncoming = false,
                Outcome = "completed",
                Timestamp = now - 54000,
                DurationSecs = 148
            }
        };

        return (chats, messages, calls);
    }

    public static (List<CommunityDto> Communities, List<ChannelDto> Channels, Dictionary<string, List<MessageDto>> ChannelMessages) CreateCommunitiesAndChannelsDemo()
    {
        var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var communities = new List<CommunityDto>
        {
            new()
            {
                Id = "120363099000001@g.us",
                Name = "Comunidad Windows & Rust Dev",
                ParticipantCount = 128,
                Subgroups =
                [
                    new() { Id = "120363099887766@g.us", Name = "Equipo ZapWin · Dev", ParticipantCount = 24, IsAnnouncement = false, IsGeneral = true },
                    new() { Id = "120363099000002@g.us", Name = "Anuncios y lanzamientos", ParticipantCount = 128, IsAnnouncement = true, IsGeneral = false },
                    new() { Id = "120363099000003@g.us", Name = "WinUI 3 & Fluent Design", ParticipantCount = 67, IsAnnouncement = false, IsGeneral = false }
                ]
            },
            new()
            {
                Id = "120363044000001@g.us",
                Name = "Familia & Amigos",
                ParticipantCount = 19,
                Subgroups =
                [
                    new() { Id = "120363044556677@g.us", Name = "Familia 🏡", ParticipantCount = 12, IsAnnouncement = false, IsGeneral = true },
                    new() { Id = "120363044000002@g.us", Name = "Viaje de verano ✈️", ParticipantCount = 9, IsAnnouncement = false, IsGeneral = false }
                ]
            }
        };

        var channels = new List<ChannelDto>
        {
            new()
            {
                Id = "120363111222333@newsletter",
                Name = "Novedades ZapWin",
                Description = "Actualizaciones del cliente nativo WinUI 3 + whatsapp-rust.",
                SubscriberCount = 18400
            },
            new()
            {
                Id = "120363444555666@newsletter",
                Name = "Windows Developer",
                Description = "Noticias sobre Windows App SDK, WinUI 3 y rendimiento nativo.",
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
                    Text = "🚀 Ya disponibles las videollamadas H.264 con webcam nativa, sincronización real de favoritos y Comunidades + Canales.",
                    Kind = "text",
                    Status = "received"
                },
                new()
                {
                    Id = "ch-2",
                    ChatId = "120363111222333@newsletter",
                    Sender = "120363111222333@newsletter",
                    SenderName = "Novedades ZapWin",
                    FromMe = false,
                    Timestamp = now - 1800,
                    Text = "✨ Todos tus nombres de contactos y grupos se sincronizan directamente desde tu teléfono vía App State.",
                    Kind = "text",
                    Status = "received"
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
                    Text = "Windows App SDK 2.7 + WinUI 3: Mica nativo, MediaCapture y notificaciones integradas en Windows 11.",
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

    private static (string? PhotoPath, string? VoicePath, string? DocPath) EnsureDemoAssets()
    {
        try
        {
            var dir = Path.Combine(Path.GetTempPath(), "ZapWinDemoAssets");
            Directory.CreateDirectory(dir);

            var photoPath = Path.Combine(dir, "vista_fluent_demo.png");
            if (!File.Exists(photoPath))
            {
                GenerateSamplePng(photoPath, 480, 280);
            }

            var voicePath = Path.Combine(dir, "nota_voz_demo.wav");
            if (!File.Exists(voicePath))
            {
                GenerateSampleWav(voicePath, 4);
            }

            var docPath = Path.Combine(dir, "ZapWin_Fase2_Resumen.txt");
            if (!File.Exists(docPath))
            {
                File.WriteAllText(docPath,
                    "ZapWin — Fase 2 (WinUI 3 + Windows App SDK + whatsapp-rust)\r\n" +
                    "=============================================================\r\n" +
                    "- Imágenes inline con visor Lightbox\r\n" +
                    "- Notas de voz reproducibles con Windows MediaPlayer\r\n" +
                    "- Adjuntos de fotos y documentos (FileOpenPicker, Ctrl+V y Drag & Drop)\r\n" +
                    "- Búsqueda de mensajes dentro del chat y global\r\n" +
                    "- Edición y eliminación de mensajes + acciones de chat (Fijar/Archivar/No leído)\r\n" +
                    "- Bandeja del sistema (tray) y badge numérico en la barra de tareas\r\n",
                    Encoding.UTF8);
            }

            return (photoPath, voicePath, docPath);
        }
        catch
        {
            return (null, null, null);
        }
    }

    private static void GenerateSamplePng(string path, int width, int height)
    {
        // Generate a crisp emerald-teal gradient graphic with subtle geometric waves using System.Drawing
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
        using var g2 = System.Drawing.Graphics.FromImage(bmp);
        g2.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
        using var fontTitle = new System.Drawing.Font("Segoe UI", 22, System.Drawing.FontStyle.Bold);
        using var fontSub = new System.Drawing.Font("Segoe UI", 12, System.Drawing.FontStyle.Regular);
        g2.DrawString("ZapWin · WinUI 3", fontTitle, System.Drawing.Brushes.White, 28, 96);
        g2.DrawString("Fluent Design + whatsapp-rust nativo", fontSub, new System.Drawing.SolidBrush(System.Drawing.Color.FromArgb(220, 255, 255, 255)), 30, 144);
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
        bw.Write((short)1); // PCM
        bw.Write(channels);
        bw.Write(sampleRate);
        bw.Write(sampleRate * channels * (bitsPerSample / 8));
        bw.Write((short)(channels * (bitsPerSample / 8)));
        bw.Write(bitsPerSample);
        bw.Write(Encoding.ASCII.GetBytes("data"));
        bw.Write(dataSize);

        // Soft pleasant 4-note chime melody
        double[] freqs = [440.0, 554.37, 659.25, 880.0];
        for (int i = 0; i < totalSamples; i++)
        {
            double t = (double)i / sampleRate;
            int noteIdx = Math.Min((int)(t * 1.0), freqs.Length - 1);
            double localT = t - noteIdx;
            double env = Math.Exp(-localT * 3.5) * Math.Min(localT * 40.0, 1.0);
            double sample = Math.Sin(2.0 * Math.PI * freqs[noteIdx] * t) * 0.28 * env;
            bw.Write((short)(sample * short.MaxValue));
        }
    }
}
