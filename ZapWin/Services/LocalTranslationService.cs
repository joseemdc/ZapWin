using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.ML.OnnxRuntime;
using Microsoft.ML.OnnxRuntime.Tensors;

namespace ZapWin.Services;

public sealed record TranslationOutcome(
    bool Success,
    string? TranslatedText,
    string? SourceLanguageCode,
    string? TargetLanguageCode,
    string? ErrorMessage = null);

public sealed record TranslationModelInfo(
    string Slug,
    string Label,
    bool IsDownloaded,
    long SizeBytes);

/// <summary>
/// 100% local, on-device neural machine translation using quantized Helsinki-NLP OPUS-MT
/// MarianMT ONNX models executed on CPU via Microsoft.ML.OnnxRuntime.
/// Zero message content ever leaves the user's computer; models download once on demand
/// from HuggingFace (Xenova/opus-mt-*) and are cached locally.
/// </summary>
public sealed class LocalTranslationService : IDisposable
{
    private static readonly HttpClient Http = new()
    {
        Timeout = TimeSpan.FromMinutes(10),
        DefaultRequestHeaders =
        {
            { "User-Agent", "ZapWin/1.0 (Local OPUS-MT ONNX Translator)" }
        }
    };

    // Direct Xenova quantized MarianMT ONNX repositories on HuggingFace (all verified Apache-2.0 / CC-BY-4.0)
    private static readonly Dictionary<(string Src, string Tgt), string> DirectModels = new()
    {
        [("en", "es")] = "Xenova/opus-mt-en-es",
        [("fr", "es")] = "Xenova/opus-mt-fr-es",
        [("de", "es")] = "Xenova/opus-mt-de-es",
        [("it", "es")] = "Xenova/opus-mt-it-es",
        [("ru", "es")] = "Xenova/opus-mt-ru-es",
        [("es", "en")] = "Xenova/opus-mt-es-en",
        [("es", "fr")] = "Xenova/opus-mt-es-fr",
        [("es", "de")] = "Xenova/opus-mt-es-de",
        [("es", "it")] = "Xenova/opus-mt-es-it",
        [("fr", "en")] = "Xenova/opus-mt-fr-en",
        [("de", "en")] = "Xenova/opus-mt-de-en",
        [("it", "en")] = "Xenova/opus-mt-it-en",
        [("ru", "en")] = "Xenova/opus-mt-ru-en",
        [("uk", "en")] = "Xenova/opus-mt-uk-en",
        [("ar", "en")] = "Xenova/opus-mt-ar-en",
        [("zh", "en")] = "Xenova/opus-mt-zh-en",
        [("ja", "en")] = "Xenova/opus-mt-ja-en",
        [("ko", "en")] = "Xenova/opus-mt-ko-en",
        [("nl", "en")] = "Xenova/opus-mt-nl-en",
        [("pl", "en")] = "Xenova/opus-mt-pl-en",
        [("tr", "en")] = "Xenova/opus-mt-tr-en",
        [("en", "fr")] = "Xenova/opus-mt-en-fr",
        [("en", "de")] = "Xenova/opus-mt-en-de",
        [("en", "it")] = "Xenova/opus-mt-en-it",
        [("romance", "en")] = "Xenova/opus-mt-ROMANCE-en",
        [("mul", "en")] = "Xenova/opus-mt-mul-en",
    };

    private static readonly HashSet<string> RomanceLanguages = new(StringComparer.OrdinalIgnoreCase)
    {
        "pt", "ca", "gl", "ro", "fr", "it", "es"
    };

    private readonly string _modelsRootDir;
    private readonly SemaphoreSlim _inferenceGate = new(1, 1);
    private readonly ConcurrentDictionary<string, SemaphoreSlim> _downloadLocks = new(StringComparer.OrdinalIgnoreCase);
    private readonly LinkedList<string> _lruOrder = new();
    private readonly Dictionary<string, MarianOnnxRuntime> _loadedModels = new(StringComparer.OrdinalIgnoreCase);
    private readonly object _cacheSync = new();
    private Dictionary<string, CachedTranslationEntry> _cache = new(StringComparer.Ordinal);
    private string? _cacheFilePath;
    private bool _disposed;

    public LocalTranslationService(string appDataRootDir)
    {
        _modelsRootDir = Path.Combine(appDataRootDir, "models", "translation");
    }

    public string ModelsDirectory => _modelsRootDir;

    public void LoadCacheForAccount(string accountDataDir)
    {
        lock (_cacheSync)
        {
            _cacheFilePath = Path.Combine(accountDataDir, "translations.json");
            _cache.Clear();
            if (File.Exists(_cacheFilePath))
            {
                try
                {
                    var json = File.ReadAllText(_cacheFilePath, Encoding.UTF8);
                    var loaded = JsonSerializer.Deserialize<Dictionary<string, CachedTranslationEntry>>(json);
                    if (loaded is not null)
                    {
                        _cache = new Dictionary<string, CachedTranslationEntry>(loaded, StringComparer.Ordinal);
                    }
                }
                catch
                {
                }
            }
        }
    }

    public CachedTranslationEntry? TryGetCached(string chatId, string messageId, string originalText, string targetLang)
    {
        var key = BuildCacheKey(chatId, messageId, originalText, targetLang);
        lock (_cacheSync)
        {
            return _cache.TryGetValue(key, out var entry) ? entry : null;
        }
    }

    private void SaveCached(string chatId, string messageId, string originalText, string sourceLang, string targetLang, string translated)
    {
        var key = BuildCacheKey(chatId, messageId, originalText, targetLang);
        string? path;
        string? payload = null;
        lock (_cacheSync)
        {
            _cache[key] = new CachedTranslationEntry
            {
                SourceLang = sourceLang,
                TargetLang = targetLang,
                TranslatedText = translated,
                UpdatedUnix = DateTimeOffset.UtcNow.ToUnixTimeSeconds()
            };
            // Keep cache bounded cleanly to 3000 messages
            if (_cache.Count > 3200)
            {
                foreach (var oldKey in _cache.OrderBy(kv => kv.Value.UpdatedUnix).Take(400).Select(kv => kv.Key).ToList())
                {
                    _cache.Remove(oldKey);
                }
            }
            path = _cacheFilePath;
            if (!string.IsNullOrEmpty(path))
            {
                payload = JsonSerializer.Serialize(_cache);
            }
        }

        if (!string.IsNullOrEmpty(path) && payload is not null)
        {
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                var tmp = path + ".tmp";
                File.WriteAllText(tmp, payload, Encoding.UTF8);
                File.Move(tmp, path, overwrite: true);
            }
            catch
            {
            }
        }
    }

    private static string BuildCacheKey(string chatId, string messageId, string originalText, string targetLang)
    {
        var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(originalText)))[..12];
        return $"{chatId}|{messageId}|{targetLang.ToLowerInvariant()}|{hash}";
    }

    public async Task<TranslationOutcome> TranslateMessageAsync(
        string chatId,
        string messageId,
        string text,
        string targetLang,
        string? explicitSourceLang = null,
        Action<string>? onStatusProgress = null,
        CancellationToken ct = default)
    {
        var clean = (text ?? string.Empty).Trim();
        if (string.IsNullOrWhiteSpace(clean))
        {
            return new TranslationOutcome(false, null, null, targetLang, "No hay texto para traducir.");
        }

        var tgt = NormalizeLang(targetLang);

        var cached = TryGetCached(chatId, messageId, clean, tgt);
        if (cached is not null)
        {
            return new TranslationOutcome(true, cached.TranslatedText, cached.SourceLang, cached.TargetLang);
        }

        var detected = !string.IsNullOrWhiteSpace(explicitSourceLang)
            ? NormalizeLang(explicitSourceLang)
            : LocalLanguageDetector.Detect(clean)?.LanguageCode;

        if (string.IsNullOrWhiteSpace(detected))
        {
            // Fallback: if translating to Spanish and detection is uncertain, assume English; otherwise Spanish.
            detected = tgt == "es" ? "en" : "es";
        }

        if (string.Equals(detected, tgt, StringComparison.OrdinalIgnoreCase))
        {
            return new TranslationOutcome(false, null, detected, tgt,
                $"Este mensaje ya está en {LocalLanguageDetector.GetDisplayNameEs(tgt)}.");
        }

        var route = ResolveModelRoute(detected, tgt);
        if (route.Count == 0)
        {
            return new TranslationOutcome(false, null, detected, tgt,
                $"Aún no hay modelo local disponible para {LocalLanguageDetector.GetDisplayNameEs(detected)} → {LocalLanguageDetector.GetDisplayNameEs(tgt)}.");
        }

        try
        {
            // Step 1: Ensure every required ONNX model in the route is downloaded locally
            for (int step = 0; step < route.Count; step++)
            {
                var (repoId, pairLabel) = route[step];
                if (!IsModelDownloaded(repoId))
                {
                    await DownloadModelAsync(repoId, pairLabel, onStatusProgress, ct);
                }
            }

            // Step 2: Run purely local CPU ONNX inference
            onStatusProgress?.Invoke($"Traduciendo del {LocalLanguageDetector.GetDisplayNameEs(detected)}…");
            string currentText = clean;
            await _inferenceGate.WaitAsync(ct);
            try
            {
                foreach (var (repoId, _) in route)
                {
                    var runtime = await Task.Run(() => GetOrLoadRuntime(repoId), ct);
                    currentText = await Task.Run(() => runtime.TranslateTextPreservingLines(currentText, ct), ct);
                }
            }
            finally
            {
                _inferenceGate.Release();
            }

            if (string.IsNullOrWhiteSpace(currentText))
            {
                return new TranslationOutcome(false, null, detected, tgt, "No se pudo generar la traducción.");
            }

            SaveCached(chatId, messageId, clean, detected, tgt, currentText);
            return new TranslationOutcome(true, currentText, detected, tgt);
        }
        catch (OperationCanceledException)
        {
            return new TranslationOutcome(false, null, detected, tgt, "Traducción cancelada.");
        }
        catch (Exception ex)
        {
            return new TranslationOutcome(false, null, detected, tgt, $"Error al traducir localmente: {ex.Message}");
        }
    }

    public static List<(string RepoId, string PairLabel)> ResolveModelRoute(string sourceLang, string targetLang)
    {
        var src = NormalizeLang(sourceLang);
        var tgt = NormalizeLang(targetLang);
        if (src == tgt) return [];

        if (DirectModels.TryGetValue((src, tgt), out var direct))
        {
            return [(direct, $"{src.ToUpperInvariant()} → {tgt.ToUpperInvariant()}")];
        }

        // Pivot locally through English (e.g., ca/pt/gl -> ROMANCE-en -> en-es; ja/zh/ar/ko/nl/pl/tr -> *-en -> en-es)
        string? toEn = null;
        string step1Label = $"{src.ToUpperInvariant()} → EN";
        if (DirectModels.TryGetValue((src, "en"), out var directToEn))
        {
            toEn = directToEn;
        }
        else if (RomanceLanguages.Contains(src) && DirectModels.TryGetValue(("romance", "en"), out var romanceToEn))
        {
            toEn = romanceToEn;
            step1Label = "Romance → EN";
        }
        else if (DirectModels.TryGetValue(("mul", "en"), out var mulToEn))
        {
            toEn = mulToEn;
            step1Label = "Multi → EN";
        }

        if (toEn is null) return [];
        if (tgt == "en") return [(toEn, step1Label)];

        if (DirectModels.TryGetValue(("en", tgt), out var enToTgt))
        {
            return [(toEn, step1Label), (enToTgt, $"EN → {tgt.ToUpperInvariant()}")];
        }

        return [];
    }

    public bool IsModelDownloaded(string repoId)
    {
        var dir = GetModelDir(repoId);
        return File.Exists(Path.Combine(dir, "config.json"))
            && File.Exists(Path.Combine(dir, "vocab.json"))
            && File.Exists(Path.Combine(dir, "source.spm"))
            && File.Exists(Path.Combine(dir, "encoder_model_quantized.onnx"))
            && File.Exists(Path.Combine(dir, "decoder_model_quantized.onnx"));
    }

    public (int ModelCount, long TotalBytes) GetDownloadedModelsSummary()
    {
        if (!Directory.Exists(_modelsRootDir)) return (0, 0);
        int count = 0;
        long bytes = 0;
        try
        {
            foreach (var sub in Directory.EnumerateDirectories(_modelsRootDir))
            {
                if (File.Exists(Path.Combine(sub, "encoder_model_quantized.onnx"))) count++;
                foreach (var f in Directory.EnumerateFiles(sub, "*", SearchOption.AllDirectories))
                {
                    try { bytes += new FileInfo(f).Length; } catch { }
                }
            }
        }
        catch { }
        return (count, bytes);
    }

    public void ClearDownloadedModels()
    {
        UnloadModels();
        try
        {
            if (Directory.Exists(_modelsRootDir))
            {
                Directory.Delete(_modelsRootDir, recursive: true);
            }
        }
        catch { }
    }

    public void UnloadModels()
    {
        if (!_inferenceGate.Wait(2000)) return;
        try
        {
            foreach (var rt in _loadedModels.Values)
            {
                try { rt.Dispose(); } catch { }
            }
            _loadedModels.Clear();
            _lruOrder.Clear();
        }
        finally
        {
            _inferenceGate.Release();
        }
    }

    private string GetModelDir(string repoId)
    {
        var safeSlug = repoId.Replace('/', '_').Replace('\\', '_');
        return Path.Combine(_modelsRootDir, safeSlug);
    }

    private async Task DownloadModelAsync(
        string repoId,
        string pairLabel,
        Action<string>? onProgress,
        CancellationToken ct)
    {
        var gate = _downloadLocks.GetOrAdd(repoId, _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(ct);
        try
        {
            if (IsModelDownloaded(repoId)) return;

            var dir = GetModelDir(repoId);
            Directory.CreateDirectory(dir);

            var files = new (string Remote, string Local, double Weight)[]
            {
                ("config.json", "config.json", 0.01),
                ("vocab.json", "vocab.json", 0.02),
                ("source.spm", "source.spm", 0.01),
                ("onnx/encoder_model_quantized.onnx", "encoder_model_quantized.onnx", 0.46),
                ("onnx/decoder_model_quantized.onnx", "decoder_model_quantized.onnx", 0.50),
            };

            double completedWeight = 0.0;
            foreach (var (remote, local, weight) in files)
            {
                var targetPath = Path.Combine(dir, local);
                if (File.Exists(targetPath) && new FileInfo(targetPath).Length > 0)
                {
                    completedWeight += weight;
                    continue;
                }

                var url = $"https://huggingface.co/{repoId}/resolve/main/{remote}";
                var tmpPath = targetPath + ".part";
                using var resp = await Http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, ct);
                resp.EnsureSuccessStatusCode();

                long total = resp.Content.Headers.ContentLength ?? -1;
                await using var netStream = await resp.Content.ReadAsStreamAsync(ct);
                await using (var fs = new FileStream(tmpPath, FileMode.Create, FileAccess.Write, FileShare.None, 81920, true))
                {
                    var buffer = new byte[81920];
                    long readSoFar = 0;
                    int lastPct = -1;
                    int n;
                    while ((n = await netStream.ReadAsync(buffer, ct)) > 0)
                    {
                        await fs.WriteAsync(buffer.AsMemory(0, n), ct);
                        readSoFar += n;
                        double fileFrac = total > 0 ? Math.Clamp((double)readSoFar / total, 0.0, 1.0) : 0.5;
                        int overallPct = (int)Math.Clamp(Math.Round((completedWeight + weight * fileFrac) * 100.0), 1, 99);
                        if (overallPct != lastPct)
                        {
                            lastPct = overallPct;
                            onProgress?.Invoke($"Descargando modelo local ({pairLabel})… {overallPct}%");
                        }
                    }
                }
                File.Move(tmpPath, targetPath, overwrite: true);
                completedWeight += weight;
            }
        }
        finally
        {
            gate.Release();
        }
    }

    private MarianOnnxRuntime GetOrLoadRuntime(string repoId)
    {
        if (_loadedModels.TryGetValue(repoId, out var existing))
        {
            _lruOrder.Remove(repoId);
            _lruOrder.AddFirst(repoId);
            return existing;
        }

        // Keep at most 2 ONNX translation models resident in RAM
        while (_loadedModels.Count >= 2 && _lruOrder.Last is not null)
        {
            var oldest = _lruOrder.Last.Value;
            _lruOrder.RemoveLast();
            if (_loadedModels.Remove(oldest, out var oldRt))
            {
                try { oldRt.Dispose(); } catch { }
            }
        }

        var runtime = MarianOnnxRuntime.Load(GetModelDir(repoId));
        _loadedModels[repoId] = runtime;
        _lruOrder.AddFirst(repoId);
        return runtime;
    }

    private static string NormalizeLang(string? code)
    {
        var c = (code ?? "es").Trim().ToLowerInvariant();
        int dash = c.IndexOf('-');
        if (dash > 0) c = c[..dash];
        return c;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        UnloadModels();
        _inferenceGate.Dispose();
    }

    public sealed class CachedTranslationEntry
    {
        [JsonPropertyName("src")] public string SourceLang { get; set; } = string.Empty;
        [JsonPropertyName("tgt")] public string TargetLang { get; set; } = string.Empty;
        [JsonPropertyName("text")] public string TranslatedText { get; set; } = string.Empty;
        [JsonPropertyName("ts")] public long UpdatedUnix { get; set; }
    }

    /// <summary>
    /// MarianMT ONNX encoder/decoder session paired with a pure-C# SentencePiece Unigram Viterbi tokenizer.
    /// </summary>
    private sealed class MarianOnnxRuntime : IDisposable
    {
        private readonly InferenceSession _encoder;
        private readonly InferenceSession _decoder;
        private readonly SentencePieceUnigram _tokenizer;
        private readonly long _decoderStartTokenId;
        private readonly long _eosTokenId;
        private readonly long _padTokenId;

        private MarianOnnxRuntime(
            InferenceSession encoder,
            InferenceSession decoder,
            SentencePieceUnigram tokenizer,
            long decoderStartTokenId,
            long eosTokenId,
            long padTokenId)
        {
            _encoder = encoder;
            _decoder = decoder;
            _tokenizer = tokenizer;
            _decoderStartTokenId = decoderStartTokenId;
            _eosTokenId = eosTokenId;
            _padTokenId = padTokenId;
        }

        public static MarianOnnxRuntime Load(string modelDir)
        {
            using var cfgDoc = JsonDocument.Parse(File.ReadAllText(Path.Combine(modelDir, "config.json"), Encoding.UTF8));
            var root = cfgDoc.RootElement;
            long decStart = root.TryGetProperty("decoder_start_token_id", out var ds) ? ds.GetInt64() : 65000;
            long eos = root.TryGetProperty("eos_token_id", out var ep) ? ep.GetInt64() : 0;
            long pad = root.TryGetProperty("pad_token_id", out var pd) ? pd.GetInt64() : decStart;

            var tokenizer = SentencePieceUnigram.Load(
                Path.Combine(modelDir, "source.spm"),
                Path.Combine(modelDir, "vocab.json"),
                eos);

            var opts = new SessionOptions
            {
                GraphOptimizationLevel = GraphOptimizationLevel.ORT_ENABLE_ALL,
                IntraOpNumThreads = Math.Clamp(Environment.ProcessorCount / 2, 1, 4),
                InterOpNumThreads = 1
            };

            var encoder = new InferenceSession(Path.Combine(modelDir, "encoder_model_quantized.onnx"), opts);
            var decoder = new InferenceSession(Path.Combine(modelDir, "decoder_model_quantized.onnx"), opts);
            return new MarianOnnxRuntime(encoder, decoder, tokenizer, decStart, eos, pad);
        }

        public string TranslateTextPreservingLines(string input, CancellationToken ct)
        {
            var normalized = input.Replace("\r\n", "\n").Replace('\r', '\n');
            var lines = normalized.Split('\n');
            var outLines = new List<string>(lines.Length);
            foreach (var line in lines)
            {
                ct.ThrowIfCancellationRequested();
                if (string.IsNullOrWhiteSpace(line))
                {
                    outLines.Add(string.Empty);
                }
                else
                {
                    outLines.Add(TranslateSingleSegment(line.Trim(), ct));
                }
            }
            return string.Join("\n", outLines).Trim();
        }

        private string TranslateSingleSegment(string text, CancellationToken ct)
        {
            var srcIds = _tokenizer.Encode(text, maxTokens: 240);
            if (srcIds.Length == 0) return text;

            int srcLen = srcIds.Length;
            var inputIdsTensor = new DenseTensor<long>(srcIds, [1, srcLen]);
            var attnMask = new long[srcLen];
            Array.Fill(attnMask, 1L);
            var attnMaskTensor = new DenseTensor<long>(attnMask, [1, srcLen]);

            // 1. Run MarianMT Encoder once
            float[] encHiddenData;
            int[] encHiddenDims;
            var encInputs = new List<NamedOnnxValue>
            {
                NamedOnnxValue.CreateFromTensor("input_ids", inputIdsTensor),
                NamedOnnxValue.CreateFromTensor("attention_mask", attnMaskTensor)
            };
            using (var encOut = _encoder.Run(encInputs))
            {
                var hidden = encOut[0].AsTensor<float>();
                encHiddenDims = hidden.Dimensions.ToArray();
                encHiddenData = hidden.ToArray();
            }

            var encHiddenTensor = new DenseTensor<float>(encHiddenData, encHiddenDims);

            // 2. Greedy autoregressive decoding with repetition guard
            int maxNewTokens = Math.Clamp(srcLen * 2 + 16, 24, 160);
            var decIds = new List<long>(maxNewTokens + 1) { _decoderStartTokenId };
            var generated = new List<long>(maxNewTokens);

            for (int step = 0; step < maxNewTokens; step++)
            {
                ct.ThrowIfCancellationRequested();

                var decIdsTensor = new DenseTensor<long>(decIds.ToArray(), [1, decIds.Count]);
                var decInputs = new List<NamedOnnxValue>
                {
                    NamedOnnxValue.CreateFromTensor("input_ids", decIdsTensor),
                    NamedOnnxValue.CreateFromTensor("encoder_hidden_states", encHiddenTensor),
                    NamedOnnxValue.CreateFromTensor("encoder_attention_mask", attnMaskTensor)
                };

                long nextToken = _eosTokenId;
                using (var decOut = _decoder.Run(decInputs))
                {
                    var logits = decOut[0].AsTensor<float>();
                    int vocabSize = logits.Dimensions[2];
                    int lastIdx = decIds.Count - 1;

                    float bestVal = float.NegativeInfinity;
                    int bestId = (int)_eosTokenId;
                    for (int v = 0; v < vocabSize; v++)
                    {
                        if (v == _padTokenId && _padTokenId != _eosTokenId) continue;
                        if (step == 0 && v == _eosTokenId) continue;
                        float val = logits[0, lastIdx, v];
                        if (val > bestVal)
                        {
                            bestVal = val;
                            bestId = v;
                        }
                    }
                    nextToken = bestId;
                }

                if (nextToken == _eosTokenId || nextToken == _padTokenId)
                {
                    break;
                }

                // Prevent degenerate 4-gram repetition loops on noisy chat strings
                if (generated.Count >= 6)
                {
                    int g = generated.Count;
                    if (generated[g - 1] == nextToken && generated[g - 2] == nextToken && generated[g - 3] == nextToken)
                    {
                        break;
                    }
                    if (generated[g - 2] == nextToken && generated[g - 4] == nextToken && generated[g - 6] == nextToken)
                    {
                        break;
                    }
                }

                generated.Add(nextToken);
                decIds.Add(nextToken);
            }

            return _tokenizer.Decode(generated);
        }

        public void Dispose()
        {
            _encoder.Dispose();
            _decoder.Dispose();
        }
    }

    /// <summary>
    /// Minimal, exact SentencePiece Unigram Viterbi tokenizer backed by source.spm + vocab.json.
    /// </summary>
    private sealed class SentencePieceUnigram
    {
        private readonly Dictionary<string, (long Id, float Score)> _pieceToEntry;
        private readonly string[] _idToPiece;
        private readonly long _eosId;
        private readonly long _unkId;
        private readonly int _maxPieceLen;

        private SentencePieceUnigram(
            Dictionary<string, (long Id, float Score)> pieceToEntry,
            string[] idToPiece,
            long eosId,
            long unkId,
            int maxPieceLen)
        {
            _pieceToEntry = pieceToEntry;
            _idToPiece = idToPiece;
            _eosId = eosId;
            _unkId = unkId;
            _maxPieceLen = maxPieceLen;
        }

        public static SentencePieceUnigram Load(string spmPath, string vocabPath, long eosId)
        {
            var vocabJson = File.ReadAllText(vocabPath, Encoding.UTF8);
            var vocab = JsonSerializer.Deserialize<Dictionary<string, long>>(vocabJson)
                ?? throw new InvalidDataException("Invalid vocab.json");

            long maxId = vocab.Values.DefaultIfEmpty(0).Max();
            var idToPiece = new string[maxId + 1];
            foreach (var (piece, id) in vocab)
            {
                if (id >= 0 && id < idToPiece.Length)
                {
                    idToPiece[id] = piece;
                }
            }

            long unkId = vocab.TryGetValue("<unk>", out var u) ? u : 1;
            var spmScores = ParseSentencePieceScores(File.ReadAllBytes(spmPath));
            var pieceToEntry = new Dictionary<string, (long Id, float Score)>(spmScores.Count, StringComparer.Ordinal);
            int maxLen = 1;

            foreach (var (piece, score) in spmScores)
            {
                if (string.IsNullOrEmpty(piece)) continue;
                if (vocab.TryGetValue(piece, out var id))
                {
                    pieceToEntry[piece] = (id, score);
                    if (piece.Length > maxLen) maxLen = piece.Length;
                }
            }

            return new SentencePieceUnigram(pieceToEntry, idToPiece, eosId, unkId, Math.Min(maxLen, 32));
        }

        public long[] Encode(string text, int maxTokens)
        {
            if (string.IsNullOrWhiteSpace(text)) return [_eosId];

            // Standard SentencePiece normalization: NFKC + collapse whitespace + leading '▁'
            var nfkc = text.Normalize(NormalizationForm.FormKC);
            var sb = new StringBuilder(nfkc.Length + 4);
            bool prevSpace = true;
            foreach (char ch in nfkc)
            {
                if (char.IsWhiteSpace(ch))
                {
                    if (!prevSpace)
                    {
                        sb.Append('\u2581');
                        prevSpace = true;
                    }
                }
                else
                {
                    if (sb.Length == 0) sb.Append('\u2581');
                    sb.Append(ch);
                    prevSpace = false;
                }
            }
            var norm = sb.ToString();
            int n = norm.Length;
            if (n == 0) return [_eosId];

            // Viterbi maximum-likelihood segmentation
            var bestScore = new double[n + 1];
            var bestPrev = new int[n + 1];
            var bestId = new long[n + 1];
            Array.Fill(bestScore, double.NegativeInfinity);
            bestScore[0] = 0.0;

            for (int i = 0; i < n; i++)
            {
                if (double.IsNegativeInfinity(bestScore[i])) continue;

                int limit = Math.Min(n, i + _maxPieceLen);
                bool matchedAny = false;
                for (int end = i + 1; end <= limit; end++)
                {
                    var sub = norm.Substring(i, end - i);
                    if (_pieceToEntry.TryGetValue(sub, out var entry))
                    {
                        matchedAny = true;
                        double cand = bestScore[i] + entry.Score;
                        if (cand > bestScore[end])
                        {
                            bestScore[end] = cand;
                            bestPrev[end] = i;
                            bestId[end] = entry.Id;
                        }
                    }
                }

                if (!matchedAny)
                {
                    int step = char.IsHighSurrogate(norm[i]) && i + 1 < n ? 2 : 1;
                    int end = i + step;
                    double cand = bestScore[i] - 18.0;
                    if (cand > bestScore[end])
                    {
                        bestScore[end] = cand;
                        bestPrev[end] = i;
                        bestId[end] = _unkId;
                    }
                }
            }

            var tokens = new List<long>(n / 2 + 2);
            int cur = n;
            while (cur > 0)
            {
                tokens.Add(bestId[cur]);
                cur = bestPrev[cur];
            }
            tokens.Reverse();

            if (tokens.Count > maxTokens - 1)
            {
                tokens.RemoveRange(maxTokens - 1, tokens.Count - (maxTokens - 1));
            }
            tokens.Add(_eosId);
            return tokens.ToArray();
        }

        public string Decode(IReadOnlyList<long> ids)
        {
            var sb = new StringBuilder(ids.Count * 4);
            foreach (long id in ids)
            {
                if (id == _eosId) break;
                if (id < 0 || id >= _idToPiece.Length) continue;
                var piece = _idToPiece[id];
                if (string.IsNullOrEmpty(piece) || piece is "<pad>" or "</s>" or "<s>" or "<unk>") continue;
                sb.Append(piece);
            }
            return sb.ToString().Replace('\u2581', ' ').Trim();
        }

        private static List<(string Piece, float Score)> ParseSentencePieceScores(byte[] data)
        {
            var result = new List<(string, float)>(32000);
            int pos = 0;
            while (pos < data.Length)
            {
                ulong tag = ReadVarint(data, ref pos);
                int fieldNum = (int)(tag >> 3);
                int wireType = (int)(tag & 0x7);

                if (fieldNum == 1 && wireType == 2)
                {
                    int len = (int)ReadVarint(data, ref pos);
                    int end = Math.Min(data.Length, pos + len);
                    string piece = string.Empty;
                    float score = -10.0f;
                    int pieceType = 1; // NORMAL

                    while (pos < end)
                    {
                        ulong subTag = ReadVarint(data, ref pos);
                        int sf = (int)(subTag >> 3);
                        int sw = (int)(subTag & 0x7);
                        if (sf == 1 && sw == 2)
                        {
                            int slen = (int)ReadVarint(data, ref pos);
                            piece = Encoding.UTF8.GetString(data, pos, Math.Min(slen, end - pos));
                            pos += slen;
                        }
                        else if (sf == 2 && sw == 5)
                        {
                            score = BitConverter.ToSingle(data, pos);
                            pos += 4;
                        }
                        else if (sf == 3 && sw == 0)
                        {
                            pieceType = (int)ReadVarint(data, ref pos);
                        }
                        else
                        {
                            SkipField(data, ref pos, sw);
                        }
                    }
                    pos = end;
                    if (pieceType is 1 or 4 && !string.IsNullOrEmpty(piece))
                    {
                        result.Add((piece, score));
                    }
                }
                else
                {
                    SkipField(data, ref pos, wireType);
                }
            }
            return result;
        }

        private static ulong ReadVarint(byte[] data, ref int pos)
        {
            ulong value = 0;
            int shift = 0;
            while (pos < data.Length)
            {
                byte b = data[pos++];
                value |= (ulong)(b & 0x7F) << shift;
                if ((b & 0x80) == 0) break;
                shift += 7;
            }
            return value;
        }

        private static void SkipField(byte[] data, ref int pos, int wireType)
        {
            switch (wireType)
            {
                case 0: ReadVarint(data, ref pos); break;
                case 1: pos += 8; break;
                case 2: int len = (int)ReadVarint(data, ref pos); pos += len; break;
                case 5: pos += 4; break;
                default: pos = data.Length; break;
            }
        }
    }
}
