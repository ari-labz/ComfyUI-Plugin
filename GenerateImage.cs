/// <summary>generate_image: draws one picture with ComfyUI, saves it to the conversation's scratchpad and hands it to Ari's vision, so she
/// checks it against what she asked for before anyone sees it. present_image (built into ARI) then shows it to the owner.</summary>
[Tool("generate_image",
      "Generate a picture with Stable Diffusion and save it to the scratchpad. Only when the user asks for a picture to be made or drawn. " +
      "You see the result first, the user doesn't: check it against every concrete detail in your prompt (subject, count, pose, features, " +
      "setting, style). If one is wrong, call generate_image again with that one thing changed, with no reply text in between: they never saw it. " +
      "Once it matches, call present_image with the saved filename. Never present a picture you haven't looked at. Never write " +
      "'Generating…' first, and don't narrate rejected attempts. To work from a picture the user attached, pass it in reference_images.",
      Access = ToolAccess.Write, TimeoutSeconds = 600)]
public class GenerateImage : Tool
{
    [Param("What to draw. Lead with the main subject, then pose or action, setting, lighting, art style, mood. Name colours, materials and framing instead of words like 'beautiful'.")]
    public string Prompt = "";

    [Param("What to avoid, e.g. \"blurry, bad anatomy, bad hands, watermark, low quality\".", Optional = true)]
    public string NegativePrompt = "";

    [Param("Filenames of pictures in the scratchpad to start from (img2img), e.g. [\"photo.png\"]. Only the first is used. Keep the same one across retries so the subject doesn't drift.", Optional = true)]
    public List<string> ReferenceImages = new();

    [Param("How far to move from the reference: 1.0 ignores it, 0.5 is halfway, 0.3 stays close. Default 0.75 with a reference.", Optional = true)]
    public double Denoise = -1;

    [Param("Width in pixels, a multiple of 64. Leave out for the default.", Optional = true)]
    public int Width;

    [Param("Height in pixels, a multiple of 64. Leave out for the default.", Optional = true)]
    public int Height;

    [Param("Denoising steps, 10-50. More is slower and finer. Leave out for the default.", Optional = true)]
    public int Steps;

    public override string? OnValidate() => string.IsNullOrWhiteSpace(Prompt) ? "Error: 'prompt' is required." : null;

    public override async Task<string> Run()
    {
        if (ComfyUIPlugin.Current is not { State: PluginState.Running } plugin)
            return "Error: image generation isn't available right now. See the ComfyUI plugin's page.";

        // A reference is looked for in the project first, then the scratchpad, where attachments land.
        string? reference = null;
        foreach (string name in ReferenceImages.Where(n => !string.IsNullOrWhiteSpace(n)))
        {
            string[] places = Path.IsPathRooted(name) ? [name] : [Path.Combine(WorkingFolder, name), Path.Combine(ScratchpadFolder, name)];
            reference = places.FirstOrDefault(File.Exists);
            if (reference is not null) break;
        }
        if (ReferenceImages.Count > 0 && reference is null)
            return $"Error: couldn't find {string.Join(", ", ReferenceImages)} in the project or the scratchpad.";

        (int defaultWidth, int defaultHeight) = plugin.Size;
        int width  = Width  > 0 ? ComfyUIPlugin.Snap(Width)  : defaultWidth;
        int height = Height > 0 ? ComfyUIPlugin.Snap(Height) : defaultHeight;
        int steps  = Steps  > 0 ? Math.Clamp(Steps, 1, 150) : plugin.Steps;
        double denoise = Denoise >= 0 ? Math.Clamp(Denoise, 0.05, 1.0) : 0.75;

        byte[] png = await ComfyRunner.Draw(plugin, Prompt.Trim(), NegativePrompt.Trim(), steps, width, height, reference, denoise, Cancelled);

        string filename = $"ari-{DateTime.UtcNow:yyyyMMdd-HHmmss-fff}.png";
        await File.WriteAllBytesAsync(Path.Combine(ScratchpadFolder, filename), png, Cancelled);

        return ReturnImage(png, "image/png",
            $"[saved: {filename}] Not shown to the user yet. Check it against every concrete detail of \"{Prompt.Trim()}\", not just the overall " +
            "feel. If something specific is wrong, call generate_image again with that one thing fixed and no reply text. Once it matches, " +
            $"call present_image with filename=\"{filename}\".");
    }

    public override string OnError(Exception error) => $"Error: image generation failed: {error.Message}";
}
