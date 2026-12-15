using System.Security.Cryptography;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

/// <summary>How to use each kind of image model. Thousands of checkpoints exist but only a handful of kinds underneath them, so the rules
/// that matter (tags or sentences, whether references are read, settings) are known per kind and shipped here; what is particular to one
/// checkpoint (its trigger words, its recommended settings) is looked up by the file's hash.</summary>
internal sealed record FamilyGuide(string Family, string Kind, string Prompt, string References, string Defaults)
{
    internal static readonly Dictionary<string, FamilyGuide> All = new()
    {
        ["sdxl"] = new("sdxl", "SDXL (Illustrious, NoobAI, Pony and other SDXL checkpoints)",
            "comma-separated tags, not sentences, 15-40 of them, most important first; anime checkpoints start \"masterpiece, best quality\", photo ones \"photo, realistic\"",
            "doesn't read a reference as a character: a reference picture is painted over (img2img), so it keeps the same picture. To draw the same character in a new pose, use a model that reads references",
            "about 25-30 steps, CFG 5-7; 832x1216 for a standing figure, 1216x832 for a scene"),
        ["pony"] = new("pony", "Pony (SDXL)",
            "comma-separated tags starting \"score_9, score_8_up, score_7_up\"",
            "painted over (img2img), like SDXL", "about 25 steps, CFG 6-7"),
        ["flux"] = new("flux", "FLUX.1",
            "one to three plain sentences: subject, style, setting; exact words in double quotes",
            "doesn't read references (FLUX.1 Kontext does; a plain FLUX.1 paints over one)",
            "schnell 4 steps at CFG 1, dev 20-30 steps; no negative prompt"),
        ["qwen"] = new("qwen", "Qwen-Image",
            "plain sentences, as detailed as needed; it spells words in double quotes correctly",
            "doesn't read references", "about 20 steps, CFG 2.5; slow"),
        ["qwen-edit"] = new("qwen-edit", "Qwen-Image-Edit",
            "an instruction in plain English: what to change and what must stay the same. To draw the same character in a new pose, say so plainly: \"Draw this exact character alone in a new pose: …; keep her hair, eyes and outfit identical.\"",
            "reads the reference as the thing to keep: it can redraw the same character in a new pose or view, not only touch the picture up",
            "about 20 steps, CFG 2.5 (4-8 with a Lightning LoRA); slow"),
        ["flux2"] = new("flux2", "FLUX.2 (klein or dev)",
            "plain English sentences: who, doing what, where, in what style; no negative prompt",
            "reads up to 4 reference pictures as the character, outfit or style to keep, and draws a new picture around them. To draw the same character in a new pose, pass her pictures in reference_images and describe the new pose; say what must stay the same",
            "klein: 4 steps at CFG 1, about a minute; dev: about 28 steps, slow"),
        ["anima"] = new("anima", "Anima (anime)",
            "Danbooru tags then two or three plain sentences; start \"masterpiece, best quality, score_7, safe,\"; tags lowercase with spaces, artist tags start with @",
            "doesn't read references: it draws from the prompt alone",
            "Turbo: 10 steps at CFG 1; Base: 30-50 steps at CFG 4-5; 832x1216 for a standing figure"),
        ["wan"] = new("wan", "Wan (video)", "one or two plain sentences with simple motion", "a starting picture becomes the first frame", "20 steps"),
    };

    /// <summary>What a Civitai "base model" name means here.</summary>
    internal static string? FromBaseModel(string baseModel) => baseModel.ToLowerInvariant() switch
    {
        var b when b.Contains("pony") => "pony",
        var b when b.Contains("illustrious") || b.Contains("noobai") || b.Contains("sdxl") => "sdxl",
        var b when b.Contains("qwen") && b.Contains("edit") => "qwen-edit",
        var b when b.Contains("qwen") => "qwen",
        var b when b.StartsWith("flux.1") => "flux",
        var b when b.StartsWith("flux.2") => "flux2",
        var b when b.Contains("anima") => "anima",
        var b when b.Contains("wan") => "wan",
        _ => null,
    };
}

/// <summary>Works out what a model file is from the names of the weights inside it, without loading it: every kind lays its layers out
/// differently, and both .safetensors and .gguf list theirs in a small header at the start of the file.</summary>
internal static class ModelInspector
{
    /// <summary>The kind of model in this file (sdxl, flux, qwen, wan, or another kind ARI can't draw with yet), or null if unknown.</summary>
    internal static string? Detect(string path)
    {
        List<string> names;
        try { names = path.EndsWith(".gguf", StringComparison.OrdinalIgnoreCase) ? GgufTensorNames(path) : SafetensorsNames(path); }
        catch { return null; }
        if (names.Count == 0) return null;
        bool Has(string part) => names.Any(n => n.Contains(part, StringComparison.Ordinal));

        string file = Path.GetFileName(path).ToLowerInvariant();
        if (Has("conditioner.embedders.1") || (Has("input_blocks.") && Has("label_emb"))) return file.Contains("pony") ? "pony" : "sdxl";
        if (Has("double_stream_modulation")) return "flux2";
        if (Has("double_blocks.") && Has("single_blocks.")) return file.Contains("kontext") ? "flux-kontext" : "flux";
        if (Has("transformer_blocks.") && Has("img_mod") && Has("txt_mod")) return file.Contains("edit") ? "qwen-edit" : "qwen";
        if (Has("llm_adapter")) return "anima";
        if (Has("patch_embedding") && Has("blocks.") && Has("head.")) return "wan";
        if (Has("input_blocks.") && Has("middle_block.")) return "sd15";
        return null;
    }

    private static List<string> SafetensorsNames(string path)
    {
        using FileStream f = File.OpenRead(path);
        Span<byte> len = stackalloc byte[8];
        f.ReadExactly(len);
        long size = BitConverter.ToInt64(len);
        if (size <= 0 || size > 100_000_000) return [];
        byte[] header = new byte[size];
        f.ReadExactly(header);
        return (JsonNode.Parse(header) as JsonObject)?.Select(kv => kv.Key).Where(k => k != "__metadata__").ToList() ?? [];
    }

    /// <summary>The tensor names from a GGUF header (version 2 or 3): skip the metadata, then read each tensor's name.</summary>
    private static List<string> GgufTensorNames(string path)
    {
        using FileStream f = File.OpenRead(path);
        using BinaryReader r = new(f);
        if (r.ReadUInt32() != 0x46554747) return [];   // "GGUF"
        uint version = r.ReadUInt32();
        if (version < 2) return [];
        ulong tensors = r.ReadUInt64(), kvs = r.ReadUInt64();
        string Str() { ulong n = r.ReadUInt64(); return n > 1_000_000 ? throw new InvalidDataException() : System.Text.Encoding.UTF8.GetString(r.ReadBytes((int)n)); }
        void Skip(uint type)
        {
            switch (type)
            {
                case 0: case 1: case 7: r.ReadByte(); break;
                case 2: case 3: r.ReadUInt16(); break;
                case 4: case 5: case 6: r.ReadUInt32(); break;
                case 10: case 11: case 12: r.ReadUInt64(); break;
                case 8: Str(); break;
                case 9: { uint t = r.ReadUInt32(); ulong n = r.ReadUInt64(); for (ulong i = 0; i < n; i++) Skip(t); break; }
                default: throw new InvalidDataException();
            }
        }
        for (ulong i = 0; i < kvs; i++) { Str(); Skip(r.ReadUInt32()); }
        List<string> names = [];
        for (ulong i = 0; i < Math.Min(tensors, 100_000UL); i++)
        {
            names.Add(Str());
            uint dims = r.ReadUInt32();
            for (uint d = 0; d < dims; d++) r.ReadUInt64();
            r.ReadUInt32(); r.ReadUInt64();   // type, offset
        }
        return names;
    }
}

/// <summary>What is known about one installed model: its kind, and what its own page says (trigger words, recommended settings).
/// Pages are found on Civitai by the file's SHA-256, so it works for any checkpoint anyone downloads; only the hash is sent, and the
/// answer is kept in model-cards.json beside the plugin so each file is hashed and looked up once.</summary>
internal sealed class ModelCard
{
    public string File { get; set; } = "";
    public long Size { get; set; }
    public long Modified { get; set; }
    public string? Family { get; set; }
    public string? Sha256 { get; set; }
    public bool LookedUp { get; set; }
    public string? PageName { get; set; }
    public string? BaseModel { get; set; }
    public List<string> TriggerWords { get; set; } = [];
    public string? Recommended { get; set; }
    public string? PageUrl { get; set; }

    /// <summary>The usage card Ari reads: the kind's rules, then anything the model's own page adds.</summary>
    internal string Usage(string family)
    {
        List<string> parts = [];
        if (FamilyGuide.All.TryGetValue(family, out FamilyGuide? g))
            parts.Add($"{g.Kind}. Prompt: {g.Prompt}. References: {g.References}. Settings: {g.Defaults}");
        if (TriggerWords.Count > 0) parts.Add($"Its page says to include: {string.Join(", ", TriggerWords.Take(8))}");
        if (!string.IsNullOrEmpty(Recommended)) parts.Add($"Its page recommends: {Recommended}");
        return string.Join(". ", parts) + ".";
    }
}

internal static class ModelCards
{
    private static readonly SemaphoreSlim gate = new(1, 1);
    private static Dictionary<string, ModelCard> cards = new(StringComparer.OrdinalIgnoreCase);
    private static readonly System.Text.Json.JsonSerializerOptions JSON = new() { WriteIndented = true };

    private static string CardsFile(ComfyUIPlugin p) => p.CardsFile;

    internal static ModelCard? Get(string file) { lock (cards) return cards.GetValueOrDefault(file); }

    /// <summary>Reads each model file's kind straight away (a header read is instant), then hashes and looks pages up in the background,
    /// since hashing a 7-20 GB file takes a while. A card is redone only when its file changes.</summary>
    internal static void Refresh(ComfyUIPlugin plugin, IEnumerable<(string Name, string Path)> files, bool lookUp)
    {
        try
        {
            if (System.IO.File.Exists(CardsFile(plugin)))
                lock (cards)
                    cards = System.Text.Json.JsonSerializer.Deserialize<Dictionary<string, ModelCard>>(System.IO.File.ReadAllText(CardsFile(plugin)))
                            is { } saved ? new(saved, StringComparer.OrdinalIgnoreCase) : cards;
        }
        catch { }

        List<ModelCard> toLookUp = [];
        foreach ((string name, string path) in files)
        {
            if (!System.IO.File.Exists(path)) continue;
            FileInfo info = new(path);
            long modified = info.LastWriteTimeUtc.Ticks;
            ModelCard card;
            lock (cards)
            {
                if (cards.TryGetValue(name, out ModelCard? known) && known.Size == info.Length && known.Modified == modified) card = known;
                else cards[name] = card = new ModelCard { File = name, Size = info.Length, Modified = modified, Family = ModelInspector.Detect(path) };
            }
            if (lookUp && !card.LookedUp) toLookUp.Add(card);
        }
        Save(plugin);
        if (toLookUp.Count == 0) return;

        Dictionary<string, string> paths = files.ToDictionary(f => f.Name, f => f.Path, StringComparer.OrdinalIgnoreCase);
        _ = Task.Run(async () =>
        {
            await gate.WaitAsync();
            try
            {
                foreach (ModelCard card in toLookUp)
                {
                    try { await LookUp(card, paths[card.File]); }
                    catch { }   // offline, or the site is down: the kind's own rules still apply, and it is tried again next start
                    Save(plugin);
                }
            }
            finally { gate.Release(); }
        });
    }

    private static async Task LookUp(ModelCard card, string path)
    {
        if (card.Sha256 is null)
        {
            await using FileStream f = new(path, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 20, FileOptions.SequentialScan);
            card.Sha256 = Convert.ToHexString(await SHA256.HashDataAsync(f)).ToLowerInvariant();
        }
        using HttpClient http = new() { Timeout = TimeSpan.FromSeconds(20) };
        http.DefaultRequestHeaders.UserAgent.ParseAdd("ARI-ComfyUI-plugin");
        HttpResponseMessage resp = await http.GetAsync($"https://civitai.com/api/v1/model-versions/by-hash/{card.Sha256}");
        if (resp.StatusCode == System.Net.HttpStatusCode.NotFound) { card.LookedUp = true; return; }   // not on Civitai: the kind's rules are all there is
        resp.EnsureSuccessStatusCode();
        JsonNode? version = JsonNode.Parse(await resp.Content.ReadAsStringAsync());
        card.BaseModel = version?["baseModel"]?.GetValue<string>();
        card.TriggerWords = version?["trainedWords"]?.AsArray().Select(w => w?.GetValue<string>()?.Trim() ?? "").Where(w => w.Length > 0).ToList() ?? [];
        card.PageName = version?["model"]?["name"]?.GetValue<string>();
        string? modelId = version?["modelId"]?.ToString();
        if (modelId is not null) card.PageUrl = $"https://civitai.com/models/{modelId}";
        if (card.Family is null && card.BaseModel is not null) card.Family = FamilyGuide.FromBaseModel(card.BaseModel);

        // The model's description and the version's notes are where creators write their recommended settings.
        string text = PlainText(version?["description"]?.GetValue<string>());
        if (modelId is not null)
            try { text += " " + PlainText(JsonNode.Parse(await http.GetStringAsync($"https://civitai.com/api/v1/models/{modelId}"))?["description"]?.GetValue<string>()); }
            catch { }
        card.Recommended = Recommendations(text);
        card.LookedUp = true;
    }

    private static string PlainText(string? html) => html is null ? "" :
        System.Net.WebUtility.HtmlDecode(Regex.Replace(Regex.Replace(html, "<(br|/p|/li|/h\\d)[^>]*>", "\n"), "<[^>]+>", " "));

    /// <summary>The settings a creator recommends, picked out of their description: steps, CFG, sampler, size, and the quality or rating
    /// tags they say to start prompts with. Only short lines that name a setting are kept, so a long page can't flood the card.</summary>
    internal static string? Recommendations(string text)
    {
        List<string> found = [];
        foreach (string raw in text.Split('\n'))
        {
            string line = Regex.Replace(raw, @"\s+", " ").Trim();
            if (line.Length is < 4 or > 220) continue;
            if (Regex.IsMatch(line, @"\b(steps?|cfg|guidance|sampler|scheduler|resolution|clip skip|positive prompt|negative prompt|quality tags?|prompt prefix|trigger)\b", RegexOptions.IgnoreCase)
                && Regex.IsMatch(line, @"\d|:|""", RegexOptions.None))
                found.Add(line.TrimEnd('.'));
            if (found.Count == 6) break;
        }
        return found.Count == 0 ? null : string.Join("; ", found.Distinct());
    }

    private static void Save(ComfyUIPlugin plugin)
    {
        try { lock (cards) System.IO.File.WriteAllText(CardsFile(plugin), System.Text.Json.JsonSerializer.Serialize(cards, JSON)); }
        catch { }
    }
}
