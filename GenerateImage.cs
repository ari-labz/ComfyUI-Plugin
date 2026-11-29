/// <summary>generate_image: draws one picture with ComfyUI, saves it to the conversation's scratchpad and hands it to Ari's vision, so she
/// checks it against what she asked for before anyone sees it. present_image (built into ARI) then shows it to the owner.</summary>
[Tool("generate_image",
      "Draw one picture with Stable Diffusion (SDXL) and save it to the scratchpad. Only when the user asks for a picture. " +
      "It is a picture model, not a writer: write the prompt as short comma-separated tags (about 15-40 words), never sentences or explanations. " +
      "It can't spell: never ask it for words, names or logos with exact text; say so and offer to lay the text out with code instead. " +
      "One call, one look: you see the result first, the user doesn't. Check it against each tag; if one detail is wrong, change only the tags for that " +
      "detail and call again (no reply text in between). Make pictures one at a time so each try learns from the last. When it matches, call present_image " +
      "with the saved filename. Never present a picture you haven't looked at, and don't narrate rejected attempts.",
      Access = ToolAccess.Write, TimeoutSeconds = 600)]
public class GenerateImage : Tool
{
    [Param("Tags, most important first, comma-separated: subject and count (1girl, red fox, old lighthouse), key features, pose or action, setting, " +
           "lighting, framing (close-up, full body, wide shot), style (anime, photo, watercolor, flat vector). Start with \"masterpiece, best quality\" for anime, " +
           "\"photo, realistic, detailed\" for photos. Example: \"masterpiece, best quality, 1girl, silver hair, blue eyes, black hoodie, sitting on rooftop, " +
           "night city, neon lights, from side\". Concrete nouns and colours beat adjectives like 'beautiful' or 'stunning'; no sentences, no 'please', no quotes.")]
    public string Prompt = "";

    [Param("Which model to draw with, by name from the list in this tool's description. Pick the one whose note fits the request. Leave out for the first (default).", Optional = true)]
    public string Model = "";

    [Param("Only true when the owner, in this conversation, plainly asked for something the plugin's Always avoid list blocks. Never on your own initiative.", Optional = true)]
    public bool LiftAvoid;

    [Param("Tags to avoid, short: \"lowres, bad anatomy, bad hands, blurry, watermark, text\". Add the specific thing that went wrong last time " +
           "(e.g. \"extra fingers\", \"person\"). Keep it under about 20 tags; a long list weakens it.", Optional = true)]
    public string NegativePrompt = "";

    [Param("A picture to start from (img2img): a file the user attached or one you made, e.g. [\"photo.png\"]. Only the first is used. " +
           "Use it whenever the user gives a picture to work from. Keep the same starting picture across retries, or the result drifts further each time.", Optional = true)]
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

    public override string? OnValidate() => string.IsNullOrWhiteSpace(Prompt) ? "Error: 'prompt' is required." : null;

    /// <summary>The installed models and what each is good at, so Ari can choose.</summary>
    public override string? DescriptionExtra => ComfyUIPlugin.Current is { State: PluginState.Running, Models.Count: > 0 } p
        ? "Models (pass the name in model): " + string.Join("; ", p.Models.Select((m, i) => $"{m.Name}{(i == 0 ? " (default)" : "")}" + (m.About.Length > 0 ? $": {m.About}" : ""))) + "."
        : null;

    public override async Task<string> Run()
    {
        if (ComfyUIPlugin.Current is not { State: PluginState.Running } plugin)
            return "Error: image generation isn't available right now. See the ComfyUI plugin's page.";

        // A reference is looked for in the project first, then the scratchpad, where attachments land.
        string? reference = null;
        // Older ARI passes a JSON array sent as text ("[\"Xy.png\"]") through as one name, brackets and all: strip those so the file is found.
        List<string> names = ReferenceImages.SelectMany(n => (n ?? "").Split(','))
            .Select(n => n.Trim().Trim('[', ']').Trim().Trim('"', '\'').Trim()).Where(n => n.Length > 0).ToList();
        foreach (string name in names)
        {
            string[] places = Path.IsPathRooted(name) ? [name] : [Path.Combine(WorkingFolder, name), Path.Combine(ScratchpadFolder, name)];
            reference = places.FirstOrDefault(File.Exists);
            if (reference is not null) break;
        }
        if (names.Count > 0 && reference is null)
            return $"Error: couldn't find {string.Join(", ", names)} in the project or the scratchpad.";

        (int defaultWidth, int defaultHeight) = plugin.Size;
        int width  = Width  > 0 ? ComfyUIPlugin.Snap(Width)  : defaultWidth;
        int height = Height > 0 ? ComfyUIPlugin.Snap(Height) : defaultHeight;
        if (plugin.FindModel(Model) is not { } model)
            return $"Error: there is no model called \"{Model}\". Models: {string.Join(", ", plugin.Models.Select(m => m.Name))}.";
        int steps  = Steps  > 0 ? Math.Clamp(Steps, 1, 150) : model.Steps ?? plugin.Steps;
        // The Always avoid list goes on every picture; only the owner, in the app, can have it lifted, and only if the setting allows.
        bool lift = LiftAvoid && plugin.MayLift && IsAdmin;
        string negative = NegativePrompt.Trim();
        if (!lift && plugin.Avoid.Length > 0) negative = negative.Length > 0 ? $"{plugin.Avoid}, {negative}" : plugin.Avoid;
        double denoise = Denoise >= 0 ? Math.Clamp(Denoise, 0.05, 1.0) : 0.75;

        byte[] png = await ComfyRunner.Draw(plugin, model, Prompt.Trim(), negative, steps, width, height, reference, denoise, Cancelled);

        string filename = $"ari-{DateTime.UtcNow:yyyyMMdd-HHmmss-fff}.png";
        await File.WriteAllBytesAsync(Path.Combine(ScratchpadFolder, filename), png, Cancelled);

        return ReturnImage(png, "image/png",
            $"[saved: {filename}] Not shown to the user yet. Check it against every concrete detail of \"{Prompt.Trim()}\", not just the overall " +
            "feel. If something specific is wrong, call generate_image again with that one thing fixed and no reply text. Once it matches, " +
            $"call present_image with filename=\"{filename}\".");
    }

    public override string OnError(Exception error) => $"Error: image generation failed: {error.Message}";
}
