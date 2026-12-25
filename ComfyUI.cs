using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

/// <summary>
/// Image generation for Ari through ComfyUI. By default the plugin installs ComfyUI natively (~/comfyui, its own Python environment) and
/// starts it on the first picture, stopping it again after a while unused so it doesn't hold memory the language models need. With
/// "Use my own ComfyUI" it draws on a ComfyUI already running somewhere else (another machine, say) and never starts or stops it.
/// The plugin only switches on with an image model to draw with: without one it says so, so Ari is never handed a generator that can't draw.
/// </summary>
[Plugin("ComfyUI", "Lets Ari generate pictures with Stable Diffusion through ComfyUI. Installs and runs ComfyUI for you, or uses one you already have.")]
public class ComfyUIPlugin : ScriptPlugin
{
    public override IReadOnlyList<PluginSetting> Settings { get; } =
    [
        new("own", "Use my own ComfyUI", PluginSettingType.Toggle, "Off: the plugin installs ComfyUI on this machine and runs it when Ari draws. On: it uses the ComfyUI at the address below, and never starts or stops it."),
        new("url", "My ComfyUI address", PluginSettingType.Text, "Only with \"Use my own ComfyUI\" on, e.g. http://192.168.1.50:8188.", "http://192.168.1.50:8188"),
        new("folder", "ComfyUI folder", PluginSettingType.Text, "Where the plugin installs ComfyUI. Empty uses ~/comfyui; an existing install there, and its models, is reused.", "~/comfyui"),
        new("checkpoint", "Image model", PluginSettingType.Text, "The checkpoint file to draw with, from models/checkpoints. Empty uses the first one found.", "waiIllustriousSDXL_v170.safetensors"),
        new("model_url", "Model to download", PluginSettingType.Text, "A Hugging Face link to a .safetensors checkpoint. Press Download model to fetch it into models/checkpoints.", "https://huggingface.co/<user>/<repo>/resolve/main/<file>.safetensors"),
        new("steps", "Steps", PluginSettingType.Text, "Denoising steps for each picture (10–50). Empty: 25.", "25"),
        new("size", "Picture size", PluginSettingType.Text, "Width x height in pixels, multiples of 64. Empty: 1024x1024.", "1024x1024"),
        new("cfg", "Prompt strength (CFG)", PluginSettingType.Text, "How closely pictures follow the prompt. Empty: 7.", "7"),
        new("sampler", "Sampler and scheduler", PluginSettingType.Text, "ComfyUI's sampler name and scheduler, separated by a space. Empty: euler normal.", "euler normal"),
        new("avoid", "Always avoid", PluginSettingType.Text, "Tags added to every picture's negative prompt, so they never appear unless the owner lifts them for one picture (see the next setting). Empty: nothing extra.", ""),
        new("allow_lift", "Owner may lift Always avoid", PluginSettingType.Toggle, "On: when the owner, chatting in the app, asks for something the Always avoid list blocks, Ari may draw that one picture without it. Never for guests or chat services."),
        new("look_up", "Look models up online", PluginSettingType.Toggle, "On: each model file's SHA-256 is looked up on Civitai once, so Ari learns its trigger words and the settings its creator recommends. Only the hash is sent. Off: Ari still knows each kind of model's rules, read from the file itself."),
        new("idle", "Unload after (minutes)", PluginSettingType.Text, "Stop ComfyUI after this long without a picture, to free its memory. 0 keeps it loaded. Empty: 10.", "10"),
    ];

    public override IReadOnlyList<PluginAction> Actions { get; } =
    [
        new("models", "Check models", "List the image models ComfyUI has."),
        new("download", "Download model", "Fetch the checkpoint in \"Model to download\" into models/checkpoints, then switch the plugin on with it."),
        new("reinstall", "Reinstall ComfyUI", "Set ComfyUI's Python environment up again. Models are kept.", Confirm: true),
    ];

    public override string ToolsDescription => "generate_image: draw a picture with Stable Diffusion (text-to-image, or from a reference image). present_image shows it to the owner.";

    internal static ComfyUIPlugin? Current => Get("comfyui") as ComfyUIPlugin;

    internal bool Remote => Flag("own");
    internal string BaseUrl => Remote ? Text("url").Trim().TrimEnd('/') : $"http://127.0.0.1:{ComfyRunner.Port}";
    internal string Folder
    {
        get
        {
            string f = Text("folder").Trim();
            if (f.StartsWith("~")) f = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), f.TrimStart('~', '/', '\\'));
            return f.Length > 0 ? f : ComfyRunner.DefaultFolder;
        }
    }
    internal string CheckpointsDir => Path.Combine(Folder, "models", "checkpoints");

    /// <summary>The checkpoint pictures are drawn with, resolved when the plugin started.</summary>
    internal string Checkpoint { get; private set; } = "";

    internal int    Steps     => int.TryParse(Text("steps"), out int s) ? Math.Clamp(s, 1, 150) : 25;
    internal double Cfg       => double.TryParse(Text("cfg"), System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out double c) ? Math.Clamp(c, 1, 30) : 7;
    internal string Sampler   => Text("sampler").Split(' ', StringSplitOptions.RemoveEmptyEntries) is { Length: > 0 } p ? p[0] : "euler";
    internal string Scheduler => Text("sampler").Split(' ', StringSplitOptions.RemoveEmptyEntries) is { Length: > 1 } p ? p[1] : "normal";
    internal string Avoid => Text("avoid").Trim();
    internal bool   MayLift => Flag("allow_lift");

    /// <summary>The models Ari can choose from: models.json in the plugin's folder (name, file, family, about, and optional steps, cfg,
    /// sampler), or, without that file, every installed checkpoint as an SDXL model. The first entry is the default.</summary>
    internal List<ImageModel> Models { get; private set; } = [];
    internal string ModelsFile => Path.Combine(PluginFolder, "models.json");
    internal string CardsFile => Path.Combine(PluginFolder, "model-cards.json");

    internal string LorasFile => Path.Combine(PluginFolder, "loras.json");

    /// <summary>The LoRAs Ari can add to a picture, from loras.json in the plugin's folder (name, file, family, trigger, strength, about).
    /// Read on each use, so a new one needs no reload.</summary>
    internal List<LoraEntry> LoadLoras()
    {
        if (!File.Exists(LorasFile)) return [];
        JsonArray arr = JsonNode.Parse(File.ReadAllText(LorasFile)) as JsonArray ?? throw new Exception($"{LorasFile} should be a JSON list of LoRAs.");
        List<LoraEntry> list = [];
        foreach (JsonNode? n in arr)
        {
            if (n is null) continue;
            string Str(string k) => n[k]?.GetValue<string>()?.Trim() ?? "";
            double strength = n["strength"] is JsonValue v && v.TryGetValue(out double d) ? d : 1.0;
            LoraEntry l = new(Str("name"), Str("file"), Str("family").ToLowerInvariant() is { Length: > 0 } f ? f : "sdxl", Str("trigger"), strength, Str("about"));
            if (l.Name.Length == 0 || l.File.Length == 0) throw new Exception($"Every LoRA in {LorasFile} needs a name and a file.");
            list.Add(l);
        }
        return list;
    }

    internal List<ImageModel> LoadModels(List<string> installed)
    {
        List<ImageModel> list = [];
        if (File.Exists(ModelsFile))
        {
            JsonArray? arr = JsonNode.Parse(File.ReadAllText(ModelsFile)) as JsonArray ?? throw new Exception($"{ModelsFile} should be a JSON list of models.");
            foreach (JsonNode? n in arr)
            {
                if (n is null) continue;
                string Str(string k) => n[k]?.GetValue<string>()?.Trim() ?? "";
                double? Num(string k) => n[k] is JsonValue v && v.TryGetValue(out double d) ? d : null;
                ImageModel m = new(Str("name"), Str("file"), Str("family").ToLowerInvariant() is { Length: > 0 } f ? f : "sdxl", Str("about"),
                                   (int?)Num("steps"), Num("cfg"), Str("sampler") is { Length: > 0 } sm ? sm : null,
                                   Str("clip") is { Length: > 0 } c1 ? c1 : null, Str("clip2") is { Length: > 0 } c2 ? c2 : null, Str("vae") is { Length: > 0 } v ? v : null,
                                   Str("lora") is { Length: > 0 } lo ? lo : null, Num("lora_strength") ?? 1.0);
                if (m.Lora is not null && m.Family != "flux2")
                    throw new Exception($"{m.Name} in {ModelsFile} has a \"lora\", which only flux2 models can use. Put other LoRAs in loras.json.");
                if (!ImageModel.Families.Contains(m.Family))
                    throw new Exception($"{m.Name} in {ModelsFile} has family \"{m.Family}\"; use {string.Join(", ", ImageModel.Families)}.");
                if (!m.Checkpoint && (m.Clip is null || m.Vae is null || (m.Family == "flux" && m.Clip2 is null)))
                    throw new Exception($"{m.Name} in {ModelsFile} needs \"clip\"{(m.Family == "flux" ? ", \"clip2\"" : "")} and \"vae\" files.");
                if (m.Name.Length == 0 || m.File.Length == 0) throw new Exception($"Every model in {ModelsFile} needs a name and a file.");
                list.Add(m);
            }
        }
        else
            list = installed.OrderBy(f => f.Equals(Checkpoint, StringComparison.OrdinalIgnoreCase) ? 0 : 1)   // the chosen image model first: it's the default
                            .Select(f => new ImageModel(Path.GetFileNameWithoutExtension(f), f,
                                ModelInspector.Detect(Path.Combine(CheckpointsDir, f)) is "pony" ? "pony" : "sdxl", "", null, null, null)).ToList();
        // Every other model in models/unet and models/diffusion_models joins by itself: its kind is read from the file and its text
        // encoder and VAE are picked from what's installed, so a model someone drops in works without anyone writing a models.json entry.
        if (!Remote)
            foreach (ImageModel found in Discover())
                if (!list.Any(m => m.File.Equals(found.File, StringComparison.OrdinalIgnoreCase)))
                    list.Add(found);
        return list;
    }

    /// <summary>Models outside models/checkpoints that ARI can draw with, each paired with the text encoder and VAE its kind needs.</summary>
    internal List<ImageModel> Discover()
    {
        List<ImageModel> found = [];
        string Models(string sub) => Path.Combine(Folder, "models", sub);
        List<string> encoders = Files(Models("text_encoders")).Concat(Files(Models("clip"))).ToList();
        List<string> vaes = Files(Models("vae"));
        string? Pick(List<string> pool, params string[] parts) =>
            pool.FirstOrDefault(f => parts.All(p => f.Contains(p, StringComparison.OrdinalIgnoreCase)));

        foreach (string dir in new[] { "diffusion_models", "unet" })
            foreach (string file in Files(Models(dir)))
            {
                string? fam = ModelInspector.Detect(Path.Combine(Models(dir), file));
                (string? clip, string? clip2, string? vae) = fam switch
                {
                    "flux"      => (Pick(encoders, "clip_l"), Pick(encoders, "t5"), Pick(vaes, "ae.")),
                    "flux2"     => (!file.Contains("klein", StringComparison.OrdinalIgnoreCase) ? Pick(encoders, "mistral")
                                   : Pick(encoders, file.Contains("9b", StringComparison.OrdinalIgnoreCase) ? "qwen_3_8b" : "qwen_3_4b"), null, Pick(vaes, "flux2")),
                    "qwen" or "qwen-edit" => (Pick(encoders, "qwen_2.5_vl"), null, Pick(vaes, "qwen_image")),
                    "anima"     => (Pick(encoders, "qwen_3_06b"), null, Pick(vaes, "qwen_image")),
                    "wan"       => (Pick(encoders, "umt5"), null, Pick(vaes, "wan")),
                    _ => (null, null, null),
                };
                if (fam is null || clip is null || vae is null || (fam == "flux" && clip2 is null))
                    continue;   // a kind ARI can't draw with yet, or its text encoder or VAE isn't installed
                string name = Regex.Replace(Path.GetFileNameWithoutExtension(file).ToLowerInvariant(), @"[^a-z0-9.]+", "-").Trim('-');
                found.Add(new ImageModel(name, file, fam, "", null, null, null, clip, clip2, vae));
            }
        return found;
    }

    private static List<string> Files(string dir) => Directory.Exists(dir)
        ? Directory.EnumerateFiles(dir, "*", SearchOption.AllDirectories)
            .Where(f => f.EndsWith(".safetensors", StringComparison.OrdinalIgnoreCase) || f.EndsWith(".gguf", StringComparison.OrdinalIgnoreCase))
            .Select(f => Path.GetRelativePath(dir, f).Replace('\\', '/')).OrderBy(f => f, StringComparer.OrdinalIgnoreCase).ToList()
        : [];

    /// <summary>Where a model's file sits: a checkpoint in models/checkpoints, anything else in models/unet or models/diffusion_models.</summary>
    internal string ModelPath(ImageModel m) => m.Checkpoint
        ? Path.Combine(CheckpointsDir, m.File)
        : new[] { "unet", "diffusion_models" }.Select(d => Path.Combine(Folder, "models", d, m.File)).FirstOrDefault(File.Exists)
          ?? Path.Combine(Folder, "models", "unet", m.File);

    /// <summary>How to use a model: its kind's rules plus what its own page says, or just the kind's rules if it hasn't been looked up.</summary>
    internal string Usage(ImageModel m) => (ModelCards.Get(m.File) ?? new ModelCard()).Usage(m.Family);

    internal ImageModel? FindModel(string? name) => string.IsNullOrWhiteSpace(name)
        ? Models.FirstOrDefault()
        : Models.FirstOrDefault(m => m.Name.Equals(name.Trim(), StringComparison.OrdinalIgnoreCase));

    internal int    IdleMinutes => int.TryParse(Text("idle"), out int m) ? Math.Max(0, m) : 10;
    internal (int W, int H) Size
    {
        get
        {
            Match m = Regex.Match(Text("size"), @"(\d+)\s*[x×*,]\s*(\d+)");
            return m.Success ? (Snap(int.Parse(m.Groups[1].Value)), Snap(int.Parse(m.Groups[2].Value))) : (1024, 1024);
        }
    }
    internal static int Snap(int px) => Math.Clamp((int)Math.Round(px / 64.0) * 64, 256, 2048);

    protected override async Task OnStart()
    {
        if (Remote)
        {
            if (!(Uri.TryCreate(BaseUrl, UriKind.Absolute, out Uri? u) && (u.Scheme == "http" || u.Scheme == "https")))
                throw new Exception("Set your ComfyUI address first, starting with http:// or https://.");
            StatusText = "Checking " + BaseUrl + "…";
        }
        else
        {
            await ComfyRunner.EnsureInstalled(Folder, text => StatusText = text);
        }

        List<string> models = await ListModels();
        string wanted = Text("checkpoint").Trim();
        if (models.Count == 0)
            throw new Exception(Remote
                ? $"The ComfyUI at {BaseUrl} has no image models. Add a checkpoint to its models/checkpoints folder, then switch this plugin off and on."
                : $"No image model installed. Put a .safetensors checkpoint in {CheckpointsDir}, or paste a Hugging Face link in \"Model to download\" and press Download model.");
        if (wanted.Length > 0 && !models.Contains(wanted, StringComparer.OrdinalIgnoreCase))
            throw new Exception($"The image model \"{wanted}\" isn't installed. Installed: {string.Join(", ", models)}. Pick one of those, or clear the setting to use the first.");
        Checkpoint = wanted.Length > 0 ? models.First(m => m.Equals(wanted, StringComparison.OrdinalIgnoreCase)) : models[0];
        Models = LoadModels(models);
        // A models.json entry whose files aren't installed is left out (its family's other files are checked when it draws).
        Models = Models.Where(m => !m.Checkpoint || models.Contains(m.File, StringComparer.OrdinalIgnoreCase)).ToList();
        if (Models.Count == 0) throw new Exception($"None of the models in {ModelsFile} is installed. Installed: {string.Join(", ", models)}.");

        // Each model's usage card: its kind read from the file, and its own page found by hash (in the background). A remote ComfyUI's files
        // can't be read from here, so there the kind comes from models.json alone.
        if (!Remote)
            ModelCards.Refresh(this, Models.Select(m => (m.File, ModelPath(m))), Flag("look_up"));

        if (!Remote && IdleMinutes == 0) await ComfyRunner.EnsureRunning(Folder);
        StatusText = $"{Models.Count} model{(Models.Count == 1 ? "" : "s")}: {string.Join(", ", Models.Select(m => m.Name))}" + (Remote ? " on " + BaseUrl : ComfyRunner.IsRunning ? " (loaded)" : " (loads on the first picture)");
    }

    protected override Task OnStop()
    {
        ComfyRunner.Stop();
        return Task.CompletedTask;
    }

    /// <summary>The checkpoints ComfyUI can draw with: asked of a remote ComfyUI, read from the folder for ours (so it needn't be running).</summary>
    internal async Task<List<string>> ListModels()
    {
        if (!Remote)
            return Directory.Exists(CheckpointsDir)
                ? Directory.EnumerateFiles(CheckpointsDir, "*", SearchOption.AllDirectories)
                    .Where(f => f.EndsWith(".safetensors", StringComparison.OrdinalIgnoreCase) || f.EndsWith(".ckpt", StringComparison.OrdinalIgnoreCase))
                    .Select(f => Path.GetRelativePath(CheckpointsDir, f).Replace('\\', '/')).OrderBy(f => f, StringComparer.OrdinalIgnoreCase).ToList()
                : [];

        using HttpClient http = new() { Timeout = TimeSpan.FromSeconds(15) };
        string json;
        try { json = await http.GetStringAsync(BaseUrl + "/object_info/CheckpointLoaderSimple"); }
        catch (Exception e) { throw new Exception($"Couldn't reach ComfyUI at {BaseUrl}: {e.Message}"); }
        JsonNode? names = JsonNode.Parse(json)?["CheckpointLoaderSimple"]?["input"]?["required"]?["ckpt_name"]?[0];
        return names is JsonArray list ? list.Select(n => n?.GetValue<string>() ?? "").Where(n => n.Length > 0).ToList() : [];
    }

    protected override async Task<string> OnAction(string key)
    {
        switch (key)
        {
            case "models":
                try
                {
                    List<string> models = await ListModels();
                    return models.Count == 0 ? "No image models found." : "Image models: " + string.Join(", ", models) + (Checkpoint.Length > 0 ? $". Drawing with {Checkpoint}." : ".");
                }
                catch (Exception e) { return e.Message; }

            case "download":
                if (Remote) return "Downloads go into the ComfyUI this plugin installs. With your own ComfyUI, add models on that machine.";
                string link = Text("model_url").Trim();
                Match m = Regex.Match(link, @"^https://huggingface\.co/[A-Za-z0-9][A-Za-z0-9._-]*/[A-Za-z0-9][A-Za-z0-9._-]*/(?:resolve|blob)/[^/]+/(?:.+/)?([^/?]+\.safetensors)(?:\?.*)?$", RegexOptions.IgnoreCase);
                // Only .safetensors from Hugging Face: that format holds plain weights, where .ckpt can carry code that runs when loaded.
                if (!m.Success) return "Paste a Hugging Face link to a .safetensors file in \"Model to download\" first (…/resolve/main/name.safetensors).";
                string file = Uri.UnescapeDataString(m.Groups[1].Value);
                string target = Path.Combine(CheckpointsDir, file);
                if (File.Exists(target)) return $"{file} is already installed.";
                Directory.CreateDirectory(CheckpointsDir);
                string part = target + ".part";
                try
                {
                    using HttpClient http = new() { Timeout = Timeout.InfiniteTimeSpan };
                    using HttpResponseMessage resp = await http.GetAsync(link.Replace("/blob/", "/resolve/"), HttpCompletionOption.ResponseHeadersRead);
                    resp.EnsureSuccessStatusCode();
                    await using (Stream from = await resp.Content.ReadAsStreamAsync())
                    await using (FileStream to = File.Create(part))
                        await from.CopyToAsync(to);
                    File.Move(part, target, overwrite: true);
                }
                catch (Exception e)
                {
                    try { File.Delete(part); } catch { }
                    return $"Download failed: {e.Message}";
                }
                if (State != PluginState.Running) await StartAsync();
                return $"Downloaded {file}." + (State == PluginState.Running ? " " + Status : "");

            case "reinstall":
                if (Remote) return "With your own ComfyUI there is nothing installed here.";
                ComfyRunner.Stop();
                ComfyRunner.Uninstall(Folder);
                try { await ComfyRunner.EnsureInstalled(Folder, text => StatusText = text); }
                catch (Exception e) { return $"Reinstall failed: {e.Message}"; }
                return "ComfyUI was set up again. Models were kept.";
        }
        return $"ComfyUI has no action called {key}.";
    }
}

/// <summary>Installs, starts, stops and draws with ComfyUI. One ComfyUI per ARI: it listens on 127.0.0.1:8188.</summary>
internal static class ComfyRunner
{
    internal const int Port = 8188;
    private const string Archive = "https://github.com/comfyanonymous/ComfyUI/archive/refs/heads/master.zip";
    private const string Marker = ".ari-installed";       // the same marker ARI's ImageGen module writes, so its installs are reused
    private const string PythonVersion = "3.12";          // the version ComfyUI recommends

    internal static string DefaultFolder => OperatingSystem.IsWindows()
        ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "comfyui")
        : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "comfyui");

    private static string VenvPython(string folder) => Path.Combine(folder, "venv", OperatingSystem.IsWindows() ? @"Scripts\python.exe" : "bin/python");

    private static readonly SemaphoreSlim gate = new(1, 1);
    private static Process? process;
    private static Timer? idleTimer;
    private static readonly object idleLock = new();
    private static int drawing;   // pictures and clips being made or waiting their turn

    internal static bool IsRunning => process is { HasExited: false };

    internal static async Task EnsureInstalled(string folder, Action<string> status)
    {
        await gate.WaitAsync();
        try
        {
            if (File.Exists(Path.Combine(folder, Marker)) && File.Exists(VenvPython(folder))) return;
            status("Installing ComfyUI (the first start takes several minutes)…");
            Directory.CreateDirectory(folder);
            if (!File.Exists(Path.Combine(folder, "main.py"))) await DownloadSource(folder);
            string python = await PythonRuntime.Ensure(PythonVersion);
            string venv = Path.Combine(folder, "venv");
            await PythonRuntime.EnsureVenv(venv, python);
            status("Installing ComfyUI's Python packages (PyTorch is large)…");
            await Exec(VenvPython(folder), ["-m", "pip", "install", "-q", "--disable-pip-version-check", "-r", Path.Combine(folder, "requirements.txt")], folder, 3600);
            File.WriteAllText(Path.Combine(folder, Marker), "1");
        }
        finally { gate.Release(); }
    }

    internal static void Uninstall(string folder)
    {
        try { File.Delete(Path.Combine(folder, Marker)); } catch { }
        try { if (Directory.Exists(Path.Combine(folder, "venv"))) Directory.Delete(Path.Combine(folder, "venv"), true); } catch { }
    }

    private static async Task DownloadSource(string folder)
    {
        string zip = Path.Combine(Path.GetTempPath(), "ari-comfyui.zip"), unpacked = Path.Combine(Path.GetTempPath(), "ari-comfyui");
        using (HttpClient http = new() { Timeout = TimeSpan.FromMinutes(10) })
            await File.WriteAllBytesAsync(zip, await http.GetByteArrayAsync(Archive));
        if (Directory.Exists(unpacked)) Directory.Delete(unpacked, true);
        System.IO.Compression.ZipFile.ExtractToDirectory(zip, unpacked);
        File.Delete(zip);
        string source = Directory.GetDirectories(unpacked) is { Length: 1 } roots ? roots[0] : unpacked;
        // Folders already there (models/, say) are left alone, so models someone put in place first are kept.
        foreach (string entry in Directory.GetFileSystemEntries(source))
        {
            string dest = Path.Combine(folder, Path.GetFileName(entry));
            if (Directory.Exists(entry)) { if (!Directory.Exists(dest)) Directory.Move(entry, dest); }
            else File.Move(entry, dest, overwrite: true);
        }
        Directory.Delete(unpacked, true);
    }

    internal static async Task EnsureRunning(string folder)
    {
        await gate.WaitAsync();
        try
        {
            if (IsRunning) return;
            if (await Answers()) return;   // one left running from an earlier start
            string main = Path.Combine(folder, "main.py");
            if (!File.Exists(main) || !File.Exists(VenvPython(folder))) throw new Exception("ComfyUI isn't installed. Switch the plugin off and on to install it.");

            // Output goes to comfyui.log in ComfyUI's folder, not a pipe: if ARI stops without switching the plugin off, the ComfyUI left
            // running keeps working (writing to a pipe nobody reads would make it fail with a broken pipe) and the next start reuses it.
            string logFile = Path.Combine(folder, "comfyui.log");
            // --disable-smart-memory: each part (text encoder, model, VAE) is freed once used, so big models fit beside ARI's language models.
            string[] args = [VenvPython(folder), main, "--port", Port.ToString(), "--listen", "127.0.0.1", "--preview-method", "none", "--disable-smart-memory"];
            ProcessStartInfo psi = Detached(args, logFile, folder);
            Process started = Process.Start(psi)!;
            process = started;

            Stopwatch sw = Stopwatch.StartNew();
            while (sw.Elapsed < TimeSpan.FromSeconds(120))
            {
                if (started.HasExited)
                {
                    string last = File.Exists(logFile) ? string.Join("\n", File.ReadLines(logFile).TakeLast(8)) : "";
                    process = null;
                    throw new Exception($"ComfyUI stopped while starting (exit code {started.ExitCode}): {last}");
                }
                if (await Answers()) return;
                await Task.Delay(500);
            }
            throw new Exception("ComfyUI didn't answer within two minutes of starting.");
        }
        finally { gate.Release(); }
    }

    /// <summary>Starts a program with its output appended to a log file rather than piped back to ARI, so it outlives ARI cleanly.</summary>
    internal static ProcessStartInfo Detached(string[] command, string logFile, string cwd)
    {
        File.AppendAllText(logFile, $"\n--- started by ARI {DateTime.Now:yyyy-MM-dd HH:mm:ss} ---\n");
        ProcessStartInfo psi;
        if (OperatingSystem.IsWindows())
        {
            // Nothing redirected, so nothing can break when ARI goes; ComfyUI's output just isn't kept there.
            psi = new(command[0]) { CreateNoWindow = true };
            foreach (string a in command.Skip(1)) psi.ArgumentList.Add(a);
        }
        else
        {
            // exec: the shell becomes the program, so stopping the process stops it.
            psi = new("/bin/sh");
            psi.ArgumentList.Add("-c");
            psi.ArgumentList.Add("exec \"$@\" >> \"$ARI_LOG\" 2>&1");
            psi.ArgumentList.Add("sh");
            foreach (string a in command) psi.ArgumentList.Add(a);
            psi.Environment["ARI_LOG"] = logFile;
        }
        psi.WorkingDirectory = cwd;
        psi.UseShellExecute = false;
        psi.Environment["PYTHONUNBUFFERED"] = "1";
        return psi;
    }

    private static async Task<bool> Answers()
    {
        try { using HttpClient http = new() { Timeout = TimeSpan.FromSeconds(2) }; return (await http.GetAsync($"http://127.0.0.1:{Port}/system_stats")).IsSuccessStatusCode; }
        catch { return false; }
    }

    internal static void Stop()
    {
        idleTimer?.Dispose(); idleTimer = null;
        try { if (process is { HasExited: false }) process.Kill(entireProcessTree: true); } catch { }
        process = null;
    }

    /// <summary>Marks ComfyUI as in use until disposed. The idle countdown only runs while nothing is being drawn, so a slow picture is
    /// never cut off by the countdown left over from the one before it.</summary>
    private sealed class InUse : IDisposable
    {
        private readonly int idleMinutes;

        internal InUse(int idleMinutes)
        {
            this.idleMinutes = idleMinutes;
            lock (idleLock)
            {
                drawing++;
                idleTimer?.Dispose();
                idleTimer = null;
            }
        }

        public void Dispose()
        {
            lock (idleLock)
            {
                if (--drawing > 0 || idleMinutes <= 0) return;
                idleTimer?.Dispose();
                idleTimer = new Timer(_ => StopIfIdle(), null, TimeSpan.FromMinutes(idleMinutes), Timeout.InfiniteTimeSpan);
            }
        }
    }

    private static void StopIfIdle()
    {
        // A picture may have started just as the countdown ran out.
        lock (idleLock)
            if (drawing == 0) Stop();
    }

    /// <summary>Draws one picture and returns its PNG bytes. With a reference image it is img2img: the reference is scaled to the size and
    /// used as the starting point, and <paramref name="denoise"/> says how far to move from it.</summary>
    internal static async Task<byte[]> Draw(ComfyUIPlugin plugin, ImageModel model, string prompt, string negative, int steps, int width, int height, IReadOnlyList<string> references, double denoise, long seed, CancellationToken ct, List<LoraEntry>? loras = null)
    {
        if (model.Video) throw new Exception($"{model.Name} makes video: use generate_video.");
        if (model.Family == "qwen-edit" && references.Count == 0) throw new Exception($"{model.Name} edits a picture: give it one in reference_images.");
        string? reference = references.FirstOrDefault();
        using IDisposable? inUse = plugin.Remote ? null : new InUse(plugin.IdleMinutes);
        if (!plugin.Remote) await EnsureRunning(plugin.Folder);
        string url = plugin.BaseUrl;
        using HttpClient http = new() { Timeout = TimeSpan.FromSeconds(60) };

        string? uploaded = null;
        if (reference is not null && model.Family != "flux2")
        {
            using MultipartFormDataContent form = new();
            form.Add(new ByteArrayContent(await File.ReadAllBytesAsync(reference, ct)), "image", Path.GetFileName(reference));
            form.Add(new StringContent("true"), "overwrite");
            HttpResponseMessage up = await http.PostAsync(url + "/upload/image", form, ct);
            if (!up.IsSuccessStatusCode) throw new Exception($"ComfyUI wouldn't take the reference image ({(int)up.StatusCode}).");
            uploaded = JsonNode.Parse(await up.Content.ReadAsStringAsync(ct))?["name"]?.GetValue<string>();
        }

        JsonObject graph;
        if (model.Family == "flux2")
        {
            // FLUX.2 reads every reference as something to keep (a character, an outfit, a style) and draws a new picture around them.
            List<string> all = [];
            foreach (string r in references.Take(ImageModel.MAX_REFERENCES))
                all.Add(await Upload(http, url, r, ct) ?? throw new Exception("ComfyUI wouldn't take a reference picture."));
            graph = BuildFlux2Graph(model, prompt, steps, width, height, all, seed, loras);
        }
        else
            graph = BuildImageGraph(plugin, model, prompt, negative, steps, width, height, uploaded, denoise, seed, loras);
        return (await RunGraph(plugin, graph, http, url, ct)).First(f => f.Name.EndsWith(".png", StringComparison.OrdinalIgnoreCase)).Bytes;
    }

    /// <summary>Makes one short clip with Wan 2.2 (text-to-video, or from a starting picture) and returns the MP4 and a still from its middle,
    /// which Ari looks at since she can't watch video. 480p-class sizes keep it within reach while ARI's language models stay loaded.</summary>
    internal static async Task<(byte[] Mp4, byte[] Still)> Film(ComfyUIPlugin plugin, ImageModel model, string prompt, string negative, int frames, int width, int height, string? reference, CancellationToken ct)
    {
        using IDisposable? inUse = plugin.Remote ? null : new InUse(plugin.IdleMinutes);
        if (!plugin.Remote) await EnsureRunning(plugin.Folder);
        string url = plugin.BaseUrl;
        using HttpClient http = new() { Timeout = TimeSpan.FromSeconds(60) };
        string? uploaded = reference is null ? null : await Upload(http, url, reference, ct);
        JsonObject g = new()
        {
            ["1"] = model.File.EndsWith(".gguf", StringComparison.OrdinalIgnoreCase)
                ? Node("UnetLoaderGGUF", new() { ["unet_name"] = model.File })
                : Node("UNETLoader", new() { ["unet_name"] = model.File, ["weight_dtype"] = "default" }),
            ["c"] = Node("CLIPLoader", new() { ["clip_name"] = model.Clip, ["type"] = "wan" }),
            ["v"] = Node("VAELoader", new() { ["vae_name"] = model.Vae }),
            ["m"] = Node("ModelSamplingSD3", new() { ["model"] = Link("1", 0), ["shift"] = 8.0 }),
            ["2"] = Node("CLIPTextEncode", new() { ["text"] = prompt, ["clip"] = Link("c", 0) }),
            ["3"] = Node("CLIPTextEncode", new() { ["text"] = negative, ["clip"] = Link("c", 0) }),
            ["4"] = Node("Wan22ImageToVideoLatent", new() { ["vae"] = Link("v", 0), ["width"] = width, ["height"] = height, ["length"] = frames, ["batch_size"] = 1 }),
            ["5"] = Node("KSampler", new()
            {
                ["model"] = Link("m", 0), ["positive"] = Link("2", 0), ["negative"] = Link("3", 0), ["latent_image"] = Link("4", 0),
                ["seed"] = Random.Shared.NextInt64(0, long.MaxValue), ["steps"] = model.Steps ?? 20, ["cfg"] = model.Cfg ?? 5.0,
                ["sampler_name"] = "uni_pc", ["scheduler"] = "simple", ["denoise"] = 1.0,
            }),
            ["6"] = Node("VAEDecode", new() { ["samples"] = Link("5", 0), ["vae"] = Link("v", 0) }),
            ["7"] = Node("CreateVideo", new() { ["images"] = Link("6", 0), ["fps"] = 24.0 }),
            ["8"] = Node("SaveVideo", new() { ["video"] = Link("7", 0), ["filename_prefix"] = "ari-video", ["format"] = "mp4", ["codec"] = "h264" }),
            ["9"] = Node("ImageFromBatch", new() { ["image"] = Link("6", 0), ["batch_index"] = frames / 2, ["length"] = 1 }),
            ["10"] = Node("SaveImage", new() { ["images"] = Link("9", 0), ["filename_prefix"] = "ari-video-still" }),
        };
        if (uploaded is not null)
        {
            g["11"] = Node("LoadImage", new() { ["image"] = uploaded });
            g["12"] = Node("ImageScale", new() { ["image"] = Link("11", 0), ["upscale_method"] = "lanczos", ["width"] = width, ["height"] = height, ["crop"] = "center" });
            g["4"]!["inputs"]!["start_image"] = Link("12", 0);
        }
        List<(string Name, byte[] Bytes)> files = await RunGraph(plugin, g, http, url, ct);
        byte[] mp4 = files.FirstOrDefault(f => f.Name.EndsWith(".mp4", StringComparison.OrdinalIgnoreCase)).Bytes ?? throw new Exception("ComfyUI didn't save the video.");
        byte[] still = files.FirstOrDefault(f => f.Name.EndsWith(".png", StringComparison.OrdinalIgnoreCase)).Bytes ?? [];
        return (mp4, still);
    }

    private static async Task<string?> Upload(HttpClient http, string url, string path, CancellationToken ct)
    {
        using MultipartFormDataContent form = new();
        form.Add(new ByteArrayContent(await File.ReadAllBytesAsync(path, ct)), "image", Path.GetFileName(path));
        form.Add(new StringContent("true"), "overwrite");
        HttpResponseMessage up = await http.PostAsync(url + "/upload/image", form, ct);
        if (!up.IsSuccessStatusCode) throw new Exception($"ComfyUI wouldn't take the starting picture ({(int)up.StatusCode}).");
        return JsonNode.Parse(await up.Content.ReadAsStringAsync(ct))?["name"]?.GetValue<string>();
    }

    /// <summary>The ComfyUI workflow for one picture. SDXL/Pony load one checkpoint; FLUX, Qwen-Image and Qwen-Image-Edit load the model
    /// (a .gguf through ComfyUI-GGUF, or .safetensors), its text encoder and its VAE separately, with each family's own sampling.</summary>
    internal static JsonObject BuildImageGraph(ComfyUIPlugin plugin, ImageModel model, string prompt, string negative, int steps, int width, int height, string? uploaded, double denoise, long seed, List<LoraEntry>? loras = null)
    {
        string fam = model.Family;
        JsonObject g = new();
        // Links are copied at each use: a JsonNode can only sit under one parent.
        Func<JsonArray> clip, vae, mdl;
        if (model.Checkpoint)
        {
            g["1"] = Node("CheckpointLoaderSimple", new() { ["ckpt_name"] = model.File });
            mdl = () => Link("1", 0); clip = () => Link("1", 1); vae = () => Link("1", 2);
        }
        else
        {
            g["1"] = model.File.EndsWith(".gguf", StringComparison.OrdinalIgnoreCase)
                ? Node("UnetLoaderGGUF", new() { ["unet_name"] = model.File })
                : Node("UNETLoader", new() { ["unet_name"] = model.File, ["weight_dtype"] = "default" });
            g["c"] = fam switch
            {
                "flux"  => Node("DualCLIPLoader", new() { ["clip_name1"] = model.Clip, ["clip_name2"] = model.Clip2, ["type"] = "flux" }),
                "anima" => Node("CLIPLoader", new() { ["clip_name"] = model.Clip, ["type"] = "stable_diffusion" }),
                _       => Node("CLIPLoader", new() { ["clip_name"] = model.Clip, ["type"] = "qwen_image" }),
            };
            g["v"] = Node("VAELoader", new() { ["vae_name"] = model.Vae });
            clip = () => Link("c", 0); vae = () => Link("v", 0); mdl = () => Link("1", 0);
            if (fam is "qwen" or "qwen-edit")
            {
                g["m"] = Node("ModelSamplingAuraFlow", new() { ["model"] = Link("1", 0), ["shift"] = fam == "qwen" ? 3.1 : 3.0 });
                mdl = () => Link("m", 0);
            }
        }

        // Each LoRA is stacked on the one before. A checkpoint's LoRAs also adjust its text encoder.
        for (int i = 0; loras is not null && i < loras.Count; i++)
        {
            string node = $"lora{i}";
            Func<JsonArray> before = mdl, beforeClip = clip;
            g[node] = model.Checkpoint
                ? Node("LoraLoader", new() { ["model"] = before(), ["clip"] = beforeClip(), ["lora_name"] = loras[i].File, ["strength_model"] = loras[i].Strength, ["strength_clip"] = loras[i].Strength })
                : Node("LoraLoaderModelOnly", new() { ["model"] = before(), ["lora_name"] = loras[i].File, ["strength_model"] = loras[i].Strength });
            mdl = () => Link(node, 0);
            if (model.Checkpoint) clip = () => Link(node, 1);
        }

        // Starting picture: Qwen-Image-Edit takes it about 1 megapixel at its own shape and reads it as an instruction; the others scale it to the size.
        if (uploaded is not null)
        {
            g["8"] = Node("LoadImage", new() { ["image"] = uploaded });
            g["9"] = fam == "qwen-edit"
                ? Node("ImageScaleToTotalPixels", new() { ["image"] = Link("8", 0), ["upscale_method"] = "lanczos", ["megapixels"] = 1.0, ["resolution_steps"] = 16 })
                : Node("ImageScale", new() { ["image"] = Link("8", 0), ["upscale_method"] = "lanczos", ["width"] = width, ["height"] = height, ["crop"] = "center" });
            g["4"] = Node("VAEEncode", new() { ["pixels"] = Link("9", 0), ["vae"] = vae() });
        }
        else
            g["4"] = model.Checkpoint
                ? Node("EmptyLatentImage", new() { ["width"] = width, ["height"] = height, ["batch_size"] = 1 })
                : Node("EmptySD3LatentImage", new() { ["width"] = width, ["height"] = height, ["batch_size"] = 1 });

        if (fam == "qwen-edit")
        {
            g["2"] = Node("TextEncodeQwenImageEditPlus", new() { ["clip"] = clip(), ["prompt"] = prompt, ["vae"] = vae(), ["image1"] = Link("9", 0) });
            g["3"] = Node("TextEncodeQwenImageEditPlus", new() { ["clip"] = clip(), ["prompt"] = negative, ["vae"] = vae(), ["image1"] = Link("9", 0) });
        }
        else
        {
            g["2"] = Node("CLIPTextEncode", new() { ["text"] = prompt, ["clip"] = clip() });
            // FLUX schnell has no negative prompt: it runs at CFG 1 on a blanked copy of the prompt.
            g["3"] = fam == "flux"
                ? Node("ConditioningZeroOut", new() { ["conditioning"] = Link("2", 0) })
                : Node("CLIPTextEncode", new() { ["text"] = negative, ["clip"] = clip() });
        }

        (int dSteps, double dCfg, string dSampler) = fam switch
        {
            "flux" => (4, 1.0, "euler simple"),
            // Anima Turbo is distilled to a few steps at CFG 1; the full model wants more steps and real guidance.
            "anima" => model.File.Contains("turbo", StringComparison.OrdinalIgnoreCase) ? (10, 1.0, "er_sde simple") : (30, 4.5, "er_sde simple"),
            "qwen" or "qwen-edit" => (20, 2.5, "euler simple"),
            _ => (plugin.Steps, plugin.Cfg, plugin.Sampler + " " + plugin.Scheduler),
        };
        string[] sampler = (model.Sampler ?? dSampler).Split(' ', StringSplitOptions.RemoveEmptyEntries);
        g["5"] = Node("KSampler", new()
        {
            ["model"] = mdl(), ["positive"] = Link("2", 0), ["negative"] = Link("3", 0), ["latent_image"] = Link("4", 0),
            ["seed"] = seed, ["steps"] = steps > 0 ? steps : model.Steps ?? dSteps, ["cfg"] = model.Cfg ?? dCfg,
            ["sampler_name"] = sampler[0], ["scheduler"] = sampler.Length > 1 ? sampler[1] : "normal",
            ["denoise"] = uploaded is null || fam == "qwen-edit" ? 1.0 : denoise,
        });
        g["6"] = Node("VAEDecode", new() { ["samples"] = Link("5", 0), ["vae"] = vae() });
        g["7"] = Node("SaveImage", new() { ["images"] = Link("6", 0), ["filename_prefix"] = "ari" });
        return g;
    }

    /// <summary>The FLUX.2 workflow: each reference is encoded and chained onto the prompt with ReferenceLatent, and the picture is drawn
    /// with FLUX.2's own scheduler. klein is distilled (a few steps, CFG 1); dev takes more steps. FLUX.2 has no negative prompt.</summary>
    internal static JsonObject BuildFlux2Graph(ImageModel model, string prompt, int steps, int width, int height, List<string> references, long seed, List<LoraEntry>? loras = null)
    {
        bool klein = model.File.Contains("klein", StringComparison.OrdinalIgnoreCase);
        JsonObject g = new()
        {
            ["1"] = model.File.EndsWith(".gguf", StringComparison.OrdinalIgnoreCase)
                ? Node("UnetLoaderGGUF", new() { ["unet_name"] = model.File })
                : Node("UNETLoader", new() { ["unet_name"] = model.File, ["weight_dtype"] = "default" }),
            ["c"] = Node("CLIPLoader", new() { ["clip_name"] = model.Clip, ["type"] = "flux2" }),
            ["v"] = Node("VAELoader", new() { ["vae_name"] = model.Vae }),
            ["2"] = Node("CLIPTextEncode", new() { ["text"] = prompt, ["clip"] = Link("c", 0) }),
        };
        string mdl = "1";
        if (model.Lora is not null)
        {
            g["lora"] = Node("LoraLoaderModelOnly", new() { ["model"] = Link("1", 0), ["lora_name"] = model.Lora, ["strength_model"] = model.LoraStrength });
            mdl = "lora";
        }
        for (int i = 0; loras is not null && i < loras.Count; i++)
        {
            g[$"lora{i}"] = Node("LoraLoaderModelOnly", new() { ["model"] = Link(mdl, 0), ["lora_name"] = loras[i].File, ["strength_model"] = loras[i].Strength });
            mdl = $"lora{i}";
        }
        string cond = "2";
        for (int i = 0; i < references.Count; i++)
        {
            g[$"r{i}"] = Node("LoadImage", new() { ["image"] = references[i] });
            g[$"s{i}"] = Node("ImageScaleToTotalPixels", new() { ["image"] = Link($"r{i}", 0), ["upscale_method"] = "lanczos", ["megapixels"] = 1.0, ["resolution_steps"] = 16 });
            g[$"e{i}"] = Node("VAEEncode", new() { ["pixels"] = Link($"s{i}", 0), ["vae"] = Link("v", 0) });
            g[$"l{i}"] = Node("ReferenceLatent", new() { ["conditioning"] = Link(cond, 0), ["latent"] = Link($"e{i}", 0) });
            cond = $"l{i}";
        }
        g["z"]  = Node("ConditioningZeroOut", new() { ["conditioning"] = Link("2", 0) });
        g["gd"] = Node("CFGGuider", new() { ["model"] = Link(mdl, 0), ["positive"] = Link(cond, 0), ["negative"] = Link("z", 0), ["cfg"] = model.Cfg ?? (klein ? 1.0 : 4.0) });
        g["sm"] = Node("KSamplerSelect", new() { ["sampler_name"] = "euler" });
        g["sg"] = Node("Flux2Scheduler", new() { ["steps"] = steps > 0 ? steps : model.Steps ?? (klein ? 4 : 28), ["width"] = width, ["height"] = height });
        g["no"] = Node("RandomNoise", new() { ["noise_seed"] = seed });
        g["4"]  = Node("EmptyFlux2LatentImage", new() { ["width"] = width, ["height"] = height, ["batch_size"] = 1 });
        g["5"]  = Node("SamplerCustomAdvanced", new() { ["noise"] = Link("no", 0), ["guider"] = Link("gd", 0), ["sampler"] = Link("sm", 0), ["sigmas"] = Link("sg", 0), ["latent_image"] = Link("4", 0) });
        g["6"]  = Node("VAEDecode", new() { ["samples"] = Link("5", 0), ["vae"] = Link("v", 0) });
        g["7"]  = Node("SaveImage", new() { ["images"] = Link("6", 0), ["filename_prefix"] = "ari" });
        return g;
    }

    /// <summary>Sends a workflow and waits for its first saved file (picture or video), returning the bytes.</summary>
    /// <summary>Sends a workflow, waits for it to finish, and returns every file it saved (name, bytes): a picture, or a video and its still.</summary>
    internal static async Task<List<(string Name, byte[] Bytes)>> RunGraph(ComfyUIPlugin plugin, JsonObject graph, HttpClient http, string url, CancellationToken ct)
    {
        HttpResponseMessage sent = await http.PostAsync(url + "/prompt",
            new StringContent(new JsonObject { ["prompt"] = graph }.ToJsonString(), System.Text.Encoding.UTF8, "application/json"), ct);
        string sentBody = await sent.Content.ReadAsStringAsync(ct);
        if (!sent.IsSuccessStatusCode) throw new Exception($"ComfyUI turned the job down ({(int)sent.StatusCode}): {Shorten(sentBody)}");
        string id = JsonNode.Parse(sentBody)?["prompt_id"]?.GetValue<string>() ?? throw new Exception("ComfyUI didn't return a job id.");

        try
        {
            int failures = 0;
            while (true)
            {
                await Task.Delay(1000, ct);
                JsonNode? entry;
                try { entry = JsonNode.Parse(await http.GetStringAsync($"{url}/history/{id}", ct))?[id]; failures = 0; }
                catch (OperationCanceledException) { throw; }
                catch (Exception e) { if (++failures >= 10) throw new Exception($"ComfyUI stopped answering: {e.Message}"); continue; }
                if (entry is null) continue;

                if (entry["status"]?["status_str"]?.GetValue<string>() == "error")
                {
                    string why = entry["status"]?["messages"]?.AsArray()
                        .FirstOrDefault(m => m?[0]?.GetValue<string>() == "execution_error")?[1]?["exception_message"]?.GetValue<string>() ?? "unknown error";
                    throw new Exception($"ComfyUI couldn't draw it: {why.Trim()}");
                }
                if (entry["status"]?["completed"]?.GetValue<bool>() != true) continue;
                List<(string, byte[])> files = [];
                foreach (JsonNode? output in entry["outputs"]?.AsObject().Select(kv => kv.Value) ?? [])
                    foreach (string kind in new[] { "images", "videos", "gifs" })
                        foreach (JsonNode? f in output?[kind]?.AsArray() ?? [])
                        {
                            string name = f?["filename"]?.GetValue<string>() ?? "";
                            if (name.Length == 0 || f?["type"]?.GetValue<string>() == "temp") continue;
                            string sub = f?["subfolder"]?.GetValue<string>() ?? "";
                            string view = $"{url}/view?filename={Uri.EscapeDataString(name)}&subfolder={Uri.EscapeDataString(sub)}&type=output";
                            files.Add((name, await http.GetByteArrayAsync(view, ct)));
                            // The picture now lives in the conversation's scratchpad, which goes when the thread closes: don't keep a copy in
                            // ComfyUI's output folder. A remote ComfyUI's folder isn't ours to touch.
                            if (!plugin.Remote) DeleteOutput(plugin.Folder, sub, name);
                        }
                if (files.Count == 0) throw new Exception("ComfyUI finished without saving anything.");
                return files;
            }
        }
        catch (OperationCanceledException)
        {
            // The reply was stopped: don't leave ComfyUI drawing a picture nobody will see.
            // Only this job: drop it from the queue if it's still waiting, interrupt only if it's the one drawing.
            try
            {
                using HttpClient quick = new() { Timeout = TimeSpan.FromSeconds(5) };
                await quick.PostAsync(url + "/queue", new StringContent(new JsonObject { ["delete"] = new JsonArray(id) }.ToJsonString(),
                    System.Text.Encoding.UTF8, "application/json"));
                JsonNode? running = JsonNode.Parse(await quick.GetStringAsync(url + "/queue"))?["queue_running"];
                if (running?.AsArray().Any(r => r?[1]?.GetValue<string>() == id) == true)
                    await quick.PostAsync(url + "/interrupt", null);
            }
            catch { }
            throw;
        }
    }

    private static void DeleteOutput(string folder, string subfolder, string name)
    {
        try
        {
            string output = Path.GetFullPath(Path.Combine(folder, "output"));
            string file = Path.GetFullPath(Path.Combine(output, subfolder, name));
            if (file.StartsWith(output + Path.DirectorySeparatorChar, StringComparison.Ordinal) && File.Exists(file)) File.Delete(file);
        }
        catch { }   // a file ComfyUI still holds open stays; the picture itself is already saved
    }

    private static JsonObject Node(string type, JsonObject inputs) => new() { ["class_type"] = type, ["inputs"] = inputs };
    private static JsonArray Link(string node, int slot) => new() { node, slot };
    private static string Shorten(string s) => s.Length > 500 ? s[..500] + "…" : s;

    private static async Task Exec(string exe, string[] args, string cwd, int timeoutSeconds)
    {
        ProcessStartInfo psi = new(exe) { WorkingDirectory = cwd, UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true };
        foreach (string a in args) psi.ArgumentList.Add(a);
        using Process p = Process.Start(psi)!;
        Task<string> output = p.StandardOutput.ReadToEndAsync();
        Task<string> error  = p.StandardError.ReadToEndAsync();
        using CancellationTokenSource cts = new(TimeSpan.FromSeconds(timeoutSeconds));
        try { await p.WaitForExitAsync(cts.Token); }
        catch (OperationCanceledException) { try { p.Kill(true); } catch { } throw new Exception("Installing ComfyUI's packages took too long."); }
        await output;
        if (p.ExitCode != 0) { string err = (await error).Trim(); throw new Exception($"Installing ComfyUI's packages failed: {(err.Length > 400 ? err[^400..] : err)}"); }
    }
}

/// <summary>One LoRA Ari can add to a picture. It only works with models of its own family; sdxl and pony share one.</summary>
internal sealed record LoraEntry(string Name, string File, string Family, string Trigger, double Strength, string About)
{
    internal bool Fits(ImageModel m) => m.Family == Family || (m.Checkpoint && Family is "sdxl" or "pony");
}

/// <summary>One model Ari can draw with. Family decides the workflow: sdxl and pony use a checkpoint; others come in later versions.</summary>
internal sealed record ImageModel(string Name, string File, string Family, string About, int? Steps, double? Cfg, string? Sampler,
                                  string? Clip = null, string? Clip2 = null, string? Vae = null,
                                  string? Lora = null, double LoraStrength = 1.0)
{
    internal static readonly string[] Families = ["sdxl", "pony", "flux", "flux2", "qwen", "qwen-edit", "anima", "wan"];
    internal const int MAX_REFERENCES = 4;   // FLUX.2's open models hold their quality up to a handful of references
    internal bool Checkpoint => Family is "sdxl" or "pony";   // everything in one file; other families name their text encoder and VAE
    internal bool ReadsReferences => Family is "flux2" or "qwen-edit";
    internal bool Video => Family == "wan";
}
