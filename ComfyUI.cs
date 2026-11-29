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
                                   (int?)Num("steps"), Num("cfg"), Str("sampler") is { Length: > 0 } sm ? sm : null);
                if (m.Name.Length == 0 || m.File.Length == 0) throw new Exception($"Every model in {ModelsFile} needs a name and a file.");
                list.Add(m);
            }
        }
        else
            list = installed.OrderBy(f => f.Equals(Checkpoint, StringComparison.OrdinalIgnoreCase) ? 0 : 1)   // the chosen image model first: it's the default
                            .Select(f => new ImageModel(Path.GetFileNameWithoutExtension(f), f, "sdxl", "", null, null, null)).ToList();
        return list;
    }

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
        Models = Models.Where(m => m.Family is not ("sdxl" or "pony") || models.Contains(m.File, StringComparer.OrdinalIgnoreCase)).ToList();
        if (Models.Count == 0) throw new Exception($"None of the models in {ModelsFile} is installed. Installed: {string.Join(", ", models)}.");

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
            string[] args = [VenvPython(folder), main, "--port", Port.ToString(), "--listen", "127.0.0.1", "--preview-method", "none"];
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

    internal static void KeepAlive(int idleMinutes)
    {
        idleTimer?.Dispose();
        idleTimer = idleMinutes > 0 ? new Timer(_ => Stop(), null, TimeSpan.FromMinutes(idleMinutes), Timeout.InfiniteTimeSpan) : null;
    }

    /// <summary>Draws one picture and returns its PNG bytes. With a reference image it is img2img: the reference is scaled to the size and
    /// used as the starting point, and <paramref name="denoise"/> says how far to move from it.</summary>
    internal static async Task<byte[]> Draw(ComfyUIPlugin plugin, ImageModel model, string prompt, string negative, int steps, int width, int height, string? reference, double denoise, CancellationToken ct)
    {
        if (model.Family is not ("sdxl" or "pony"))
            throw new Exception($"{model.Name} is a {model.Family} model, which this version of the plugin can't draw with yet.");
        if (!plugin.Remote) await EnsureRunning(plugin.Folder);
        string url = plugin.BaseUrl;
        using HttpClient http = new() { Timeout = TimeSpan.FromSeconds(60) };

        string? uploaded = null;
        if (reference is not null)
        {
            using MultipartFormDataContent form = new();
            form.Add(new ByteArrayContent(await File.ReadAllBytesAsync(reference, ct)), "image", Path.GetFileName(reference));
            form.Add(new StringContent("true"), "overwrite");
            HttpResponseMessage up = await http.PostAsync(url + "/upload/image", form, ct);
            if (!up.IsSuccessStatusCode) throw new Exception($"ComfyUI wouldn't take the reference image ({(int)up.StatusCode}).");
            uploaded = JsonNode.Parse(await up.Content.ReadAsStringAsync(ct))?["name"]?.GetValue<string>();
        }

        long seed = Random.Shared.NextInt64(0, long.MaxValue);
        JsonObject graph = new()
        {
            ["1"] = Node("CheckpointLoaderSimple", new() { ["ckpt_name"] = model.File }),
            ["2"] = Node("CLIPTextEncode", new() { ["text"] = prompt,   ["clip"] = Link("1", 1) }),
            ["3"] = Node("CLIPTextEncode", new() { ["text"] = negative, ["clip"] = Link("1", 1) }),
            ["6"] = Node("VAEDecode", new() { ["samples"] = Link("5", 0), ["vae"] = Link("1", 2) }),
            ["7"] = Node("SaveImage", new() { ["images"] = Link("6", 0), ["filename_prefix"] = "ari" }),
        };
        if (uploaded is null)
            graph["4"] = Node("EmptyLatentImage", new() { ["width"] = width, ["height"] = height, ["batch_size"] = 1 });
        else
        {
            graph["8"]  = Node("LoadImage", new() { ["image"] = uploaded });
            graph["9"]  = Node("ImageScale", new() { ["image"] = Link("8", 0), ["upscale_method"] = "lanczos", ["width"] = width, ["height"] = height, ["crop"] = "center" });
            graph["4"]  = Node("VAEEncode", new() { ["pixels"] = Link("9", 0), ["vae"] = Link("1", 2) });
        }
        graph["5"] = Node("KSampler", new()
        {
            ["model"] = Link("1", 0), ["positive"] = Link("2", 0), ["negative"] = Link("3", 0), ["latent_image"] = Link("4", 0),
            ["seed"] = seed, ["steps"] = steps, ["cfg"] = model.Cfg ?? plugin.Cfg,
            ["sampler_name"] = model.Sampler?.Split(' ')[0] ?? plugin.Sampler,
            ["scheduler"] = model.Sampler?.Split(' ') is { Length: > 1 } sp ? sp[1] : plugin.Scheduler,
            ["denoise"] = uploaded is null ? 1.0 : denoise,
        });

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
                foreach (JsonNode? output in entry["outputs"]?.AsObject().Select(kv => kv.Value) ?? [])
                    if (output?["images"]?.AsArray().FirstOrDefault() is { } image)
                    {
                        string view = $"{url}/view?filename={Uri.EscapeDataString(image["filename"]!.GetValue<string>())}" +
                                      $"&subfolder={Uri.EscapeDataString(image["subfolder"]?.GetValue<string>() ?? "")}&type={image["type"]?.GetValue<string>() ?? "output"}";
                        return await http.GetByteArrayAsync(view, ct);
                    }
            }
        }
        catch (OperationCanceledException)
        {
            // The reply was stopped: don't leave ComfyUI drawing a picture nobody will see.
            try { using HttpClient quick = new() { Timeout = TimeSpan.FromSeconds(5) }; await quick.PostAsync(url + "/interrupt", null); } catch { }
            throw;
        }
        finally
        {
            if (!plugin.Remote) KeepAlive(plugin.IdleMinutes);
        }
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

/// <summary>One model Ari can draw with. Family decides the workflow: sdxl and pony use a checkpoint; others come in later versions.</summary>
internal sealed record ImageModel(string Name, string File, string Family, string About, int? Steps, double? Cfg, string? Sampler);
