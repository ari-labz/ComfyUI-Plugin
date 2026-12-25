/// <summary>generate_image: draws one picture with ComfyUI, saves it to the conversation's scratchpad and hands it to Ari's vision, so she
/// checks it against what she asked for before anyone sees it. present_image (built into ARI) then shows it to the owner.</summary>
[Tool("generate_image",
      "Draw one picture and save it to the scratchpad. Only when the user asks for a picture. Pick the model from the list below by its note. " +
      "How to write the prompt depends on the model's kind: sdxl and pony models want short comma-separated tags (15-40 words), never sentences, and can't spell; " +
      "flux and qwen models want one to three plain sentences (subject, style, setting), with any exact words in double quotes, and qwen spells them correctly; " +
      "qwen-edit changes a picture you pass in reference_images, so describe only the change and what must stay the same. " +
      "One call, one look: you see the result first, the user doesn't. Check the subject, colours, clothes, pose and place; if one is clearly wrong, change only the tags for that " +
      "detail and call again with the same seed (no reply text in between). Make pictures one at a time so each try learns from the last. Small differences are fine. When it is right, call present_image " +
      "with the saved filename. Never present a picture you haven't looked at, and don't narrate rejected attempts.",
      Access = ToolAccess.Write, TimeoutSeconds = 7200)]
public class GenerateImage : Tool
{
    private const int NEW_SEEDS_BELOW = 1_000_000_000;   // short enough for Ari to copy without a slip

    [Param("What to draw. For sdxl/pony: tags, most important first: subject and count (1girl, red fox), features, pose, setting, lighting, framing, style; " +
           "start with \"masterpiece, best quality\" for anime or \"photo, realistic, detailed\" for photos, e.g. \"masterpiece, best quality, 1girl, silver hair, " +
           "black hoodie, sitting on rooftop, night city, neon lights\". For flux/qwen: plain sentences, e.g. \"A minimalist logo on black: the word \\\"Nova\\\" in " +
           "white brush calligraphy, centered.\" For qwen-edit: the change, e.g. \"Make the background a starry sky; keep the lettering exactly as it is.\" " +
           "Concrete nouns and colours beat adjectives like 'beautiful'.")]
    public string Prompt = "";

    [Param("Which model to draw with, by name from the list in this tool's description. Pick the one whose note fits the request. Leave out for the first (default).", Optional = true)]
    public string Model = "";

    [Param("LoRAs to add, by name from the list in this tool's description, for example to draw a particular character. None, one or several; " +
           "each must be for the model's kind. Leave out when none fits.", Optional = true)]
    public List<string> Loras = new();

    [Param("Only true when the owner, in this conversation, plainly asked for something the plugin's Always avoid list blocks. Never on your own initiative.", Optional = true)]
    public bool LiftAvoid;

    [Param("Tags to avoid, short: \"lowres, bad anatomy, bad hands, blurry, watermark, text\". Add the specific thing that went wrong last time " +
           "(e.g. \"extra fingers\", \"person\"). Keep it under about 20 tags; a long list weakens it.", Optional = true)]
    public string NegativePrompt = "";

    [Param("Pictures to work from: files the user attached, ones you made, or pictures in your brain by their path in the note " +
           "(e.g. [\"Images/front.png\", \"Images/face.png\"]; they work as they are). What happens depends on the model (its usage note " +
           "says): models that read references (flux2, qwen-edit) keep the character, outfit or style in them and draw something new around it; flux2 takes up to " +
           "4. Other models only paint over the first one (img2img). Keep the same pictures across retries, or the result drifts further each time.", Optional = true)]
    public List<string> ReferenceImages = new();

    [Param("With a starting picture, how much to change it: 0.2-0.35 keeps the layout and only touches up; 0.45-0.6 restyles but keeps the shapes; " +
           "0.7-0.85 keeps only the rough composition. Default 0.75. Move in steps of about 0.1 between tries.", Optional = true)]
    public double Denoise = -1;

    [Param("Width in pixels, a multiple of 64. SDXL works best near 1024x1024 in total: 1216x832 for landscape, 832x1216 for portrait. Leave out for square.", Optional = true)]
    public int Width;

    [Param("Height in pixels, a multiple of 64. Leave out for the default.", Optional = true)]
    public int Height;

    [Param("Steps, 20-35. Leave out for the default; more rarely fixes a wrong picture, a better prompt does.", Optional = true)]
    public int Steps;

    [Param("Leave out for a new picture. To fix one detail, pass the seed its result gave, with the same model, size and prompt apart from that detail: the " +
           "rest of the picture then stays close to what it was. If the whole picture is wrong, leave it out.", Optional = true)]
    public long Seed = -1;

    public override string? OnValidate() => string.IsNullOrWhiteSpace(Prompt) ? "Error: 'prompt' is required." : null;

    /// <summary>The installed models and what each is good at, so Ari can choose.</summary>
    public override string? DescriptionExtra => ComfyUIPlugin.Current is { State: PluginState.Running, Models.Count: > 0 } p
        ? "Models (pass the name in model), each with how to use it:\n" + string.Join("\n", p.Models.Where(m => !m.Video).Select((m, i) =>
            $"- {m.Name}{(i == 0 ? " (default)" : "")}" + (m.About.Length > 0 ? $": {m.About}" : "") + $". How to use it: {p.Usage(m)}")) + LoraList(p)
        : null;

    private static string LoraList(ComfyUIPlugin plugin)
    {
        List<LoraEntry> loras = plugin.LoadLoras();
        return loras.Count == 0 ? "" : "\nLoRAs (pass names in loras; each only works with its kind of model, and two characters' LoRAs together can mix their features):\n" +
            string.Join("\n", loras.Select(l => $"- {l.Name} ({l.Family} models)" + (l.About.Length > 0 ? $": {l.About}" : "")));
    }

    public override async Task<string> Run()
    {
        if (ComfyUIPlugin.Current is not { State: PluginState.Running } plugin)
            return "Error: image generation isn't available right now. See the ComfyUI plugin's page.";

        // A reference is looked for in the project first, then the scratchpad, where attachments land.
        List<string> references = [];
        // Older ARI passes a JSON array sent as text ("[\"Xy.png\"]") through as one name, brackets and all: strip those so the file is found.
        List<string> names = ReferenceImages.SelectMany(n => (n ?? "").Split(','))
            .Select(n => n.Trim().Trim('[', ']').Trim().Trim('"', '\'').Trim()).Where(n => n.Length > 0).ToList();
        List<string> missing = [];
        foreach (string name in names)
        {
            string[] places = Path.IsPathRooted(name) ? [name] : [Path.Combine(WorkingFolder, name), Path.Combine(ScratchpadFolder, name)];
            if (places.FirstOrDefault(File.Exists) is { } found)
                references.Add(found);
            else
                missing.Add(name);
        }
        if (missing.Count > 0)
            return $"Error: couldn't find {string.Join(", ", missing)} in the project or the scratchpad.";
        string? reference = references.FirstOrDefault();

        (int defaultWidth, int defaultHeight) = plugin.Size;
        int width  = Width  > 0 ? ComfyUIPlugin.Snap(Width)  : defaultWidth;
        int height = Height > 0 ? ComfyUIPlugin.Snap(Height) : defaultHeight;
        if (plugin.FindModel(Model) is not { } model)
            return $"Error: there is no model called \"{Model}\". Models: {string.Join(", ", plugin.Models.Select(m => m.Name))}.";
        List<LoraEntry> known = Loras.Count > 0 ? plugin.LoadLoras() : [];
        List<LoraEntry> loras = [];
        foreach (string name in Loras.SelectMany(n => (n ?? "").Split(',')).Select(n => n.Trim().Trim('[', ']', '"', '\'', ' ')).Where(n => n.Length > 0))
        {
            if (known.FirstOrDefault(l => l.Name.Equals(name, StringComparison.OrdinalIgnoreCase)) is not { } lora)
                return $"Error: there is no LoRA called \"{name}\". LoRAs: {string.Join(", ", plugin.LoadLoras().Select(l => l.Name))}.";
            if (!lora.Fits(model))
                return $"Error: the {lora.Name} LoRA is for {lora.Family} models and {model.Name} is {model.Family}. Nothing was drawn. Models it fits: " +
                       $"{string.Join(", ", plugin.Models.Where(lora.Fits).Select(m => m.Name))}.";
            loras.Add(lora);
        }
        // A LoRA only answers to its trigger word, so it is added when the prompt leaves it out.
        string prompt = Prompt.Trim();
        foreach (LoraEntry l in loras.Where(l => l.Trigger.Length > 0 && !prompt.Contains(l.Trigger, StringComparison.OrdinalIgnoreCase)))
            prompt = $"{l.Trigger}, {prompt}";
        double denoise_ = Denoise >= 0 ? Math.Clamp(Denoise, 0.05, 1.0) : 0.75;
        if (model.Checkpoint && NotTags(Prompt) is { } why)
            return $"Error: {model.Name} reads tags, not sentences, and this prompt {why}. Nothing was drawn. Rewrite it as 15-40 short comma-separated tags, " +
                   "most important first: quality, subject and count, features (hair, eyes, ears, body), outfit, pose, view and framing, background. " +
                   "e.g. \"masterpiece, best quality, 1girl, solo, long hair, gradient hair, pointed ears, golden eyes, purple crop top, pleated skirt, " +
                   "standing, full body, front view, white background\". Describe an original character by her features, not by another character's name. " +
                   $"How to use {model.Name}: {plugin.Usage(model)}";
        if (reference is not null && model.Checkpoint && denoise_ > 0.6
            && (plugin.Models.FirstOrDefault(m => m.Family == "flux2") ?? plugin.Models.FirstOrDefault(m => m.Family == "qwen-edit")) is { } editor)
            return $"Error: {model.Name} doesn't read a reference picture as a character: at this strength it would lose her look, and at a low one it " +
                   $"repaints the same picture. Nothing was drawn. To draw the same character in a new pose or view, use model=\"{editor.Name}\" with the picture in " +
                   $"reference_images and a plain-English prompt like \"The character in the reference images, alone, sitting on a stool, side view, full body; keep her " +
                   "hair, eyes and outfit identical.\" Use this model with a reference only to touch a picture up (denoise 0.2-0.45).";
        int steps  = Steps  > 0 ? Math.Clamp(Steps, 1, 150) : 0;   // 0: the model's own steps, or its family's default
        // The Always avoid list goes on every picture; only the owner, in the app, can have it lifted, and only if the setting allows.
        bool lift = LiftAvoid && plugin.MayLift && IsAdmin;
        string negative = NegativePrompt.Trim();
        if (!lift && plugin.Avoid.Length > 0) negative = negative.Length > 0 ? $"{plugin.Avoid}, {negative}" : plugin.Avoid;


        long seed = Seed >= 0 ? Seed : Random.Shared.Next(1, NEW_SEEDS_BELOW);

        byte[] png = await ComfyRunner.Draw(plugin, model, prompt, negative, steps, width, height, references, denoise_, seed, Cancelled, loras);

        string filename = $"ari-{DateTime.UtcNow:yyyyMMdd-HHmmss-fff}.png";
        await File.WriteAllBytesAsync(Path.Combine(ScratchpadFolder, filename), png, Cancelled);

        return ReturnImage(png, "image/png",
            $"[saved: {filename}, seed {seed}] Not shown to the user yet. You asked for \"{Prompt.Trim()}\". Is it the right subject, with the right colours, clothes, " +
            $"pose and place? Small differences, like the shape of a logo or an object in the background, are fine: show it. If one of those is clearly wrong, call generate_image again with seed={seed} and that one thing fixed, and no reply text. When it is right, " +
            $"call present_image with filename=\"{filename}\" before you say anything about it: the user can't see it until you do.");
    }

    private static readonly HashSet<string> GLUE_WORDS = new(StringComparer.OrdinalIgnoreCase)
        { "the", "a", "an", "is", "are", "of", "her", "his", "she", "he", "it", "its", "that", "which", "who", "has", "have", "should", "would", "very", "and", "but", "while" };

    /// <summary>Why a prompt reads as prose rather than tags (SDXL only reads the first ~75 tokens well and was trained on tags), or null if it's fine.</summary>
    internal static string? NotTags(string prompt)
    {
        string[] words = prompt.Split((char[])[' ', '\n', '\t', ','], StringSplitOptions.RemoveEmptyEntries);
        if (words.Length > 70) return $"is {words.Length} words long, and the model loses everything past about 60";
        if (words.Length < 12) return null;
        int commas = prompt.Count(c => c == ',');
        int glue = words.Count(w => GLUE_WORDS.Contains(w.Trim('.', ';', ':', '(', ')')));
        if (commas * 5 < words.Length) return "has too few commas, so it reads as sentences";
        if (glue * 5 > words.Length) return "is mostly sentence words like \"the\", \"is\" and \"her\"";
        return null;
    }

    public override string OnError(Exception error) => $"Error: image generation failed: {error.Message}";
}
