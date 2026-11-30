/// <summary>generate_video: one short clip with Wan 2.2 through ComfyUI, from text or from a starting picture. Ari can't watch video, so she gets a
/// still from the middle of the clip to check, then shows the clip with deliver_file.</summary>
[Tool("generate_video",
      "Make one short video clip (about 1-5 seconds, no sound) and save it to the scratchpad as an MP4. Only when the user asks for a video or an animation. " +
      "It is slow: several minutes to over ten for one clip, so tell the user it's started and let it run. Works best from a starting picture (make one " +
      "with generate_image first, or use one the user gave) with simple motion: a camera pan, hair or water moving, a person turning or walking. Fast action, " +
      "hands and text come out warped. You get one still from the middle to check against the request; when it fits, show the clip with deliver_file.",
      Access = ToolAccess.Write, TimeoutSeconds = 3600)]
public class GenerateVideo : Tool
{
    [Param("What happens, in one to three plain sentences: the subject, the motion, the camera, the setting and style. E.g. \"A red fox in autumn leaves " +
           "lifts its head and looks at the camera; leaves drift down; slow push-in; golden evening light.\"")]
    public string Prompt = "";

    [Param("A picture to start from, by filename in the scratchpad, e.g. [\"fox.png\"]. The clip begins from it. Strongly recommended.", Optional = true)]
    public List<string> ReferenceImages = new();

    [Param("Length in seconds, 1 to 5. Default 3. Longer takes much longer to make.", Optional = true)]
    public double Seconds = 3;

    [Param("landscape (832x480, the default), portrait (480x832, for phone video) or square (640x640).", Optional = true, Options = "landscape,portrait,square")]
    public string Shape = "landscape";

    [Param("Which video model, by name. Leave out for the first one.", Optional = true)]
    public string Model = "";

    public override string? OnValidate() => string.IsNullOrWhiteSpace(Prompt) ? "Error: 'prompt' is required." : null;

    public override string? DescriptionExtra => ComfyUIPlugin.Current is { State: PluginState.Running } p && p.Models.Any(m => m.Video)
        ? "Video models: " + string.Join("; ", p.Models.Where(m => m.Video).Select(m => m.Name + (m.About.Length > 0 ? ": " + m.About : ""))) + "."
        : "No video model is set up yet, so this can't run.";

    public override async Task<string> Run()
    {
        if (ComfyUIPlugin.Current is not { State: PluginState.Running } plugin)
            return "Error: video isn't available right now. See the ComfyUI plugin's page.";
        ImageModel? model = string.IsNullOrWhiteSpace(Model) ? plugin.Models.FirstOrDefault(m => m.Video)
                          : plugin.Models.FirstOrDefault(m => m.Video && m.Name.Equals(Model.Trim(), StringComparison.OrdinalIgnoreCase));
        if (model is null) return "Error: no video model by that name. " + (DescriptionExtra ?? "");

        string? reference = null;
        List<string> names = ReferenceImages.SelectMany(n => (n ?? "").Split(','))
            .Select(n => n.Trim().Trim('[', ']').Trim().Trim('"', '\'').Trim()).Where(n => n.Length > 0).ToList();
        foreach (string name in names)
        {
            string[] places = Path.IsPathRooted(name) ? [name] : [Path.Combine(WorkingFolder, name), Path.Combine(ScratchpadFolder, name)];
            reference = places.FirstOrDefault(File.Exists);
            if (reference is not null) break;
        }
        if (names.Count > 0 && reference is null) return $"Error: couldn't find {string.Join(", ", names)} in the project or the scratchpad.";

        (int w, int h) = (Shape ?? "").Trim().ToLowerInvariant() switch { "portrait" => (480, 832), "square" => (640, 640), _ => (832, 480) };
        int frames = (int)Math.Round(Math.Clamp(Seconds, 1, 5) * 24 / 4) * 4 + 1;   // Wan wants 4n+1 frames at 24 fps
        string negative = "blurry, low quality, distorted, deformed, static, watermark, text";
        if (plugin.Avoid.Length > 0) negative = plugin.Avoid + ", " + negative;

        (byte[] mp4, byte[] still) = await ComfyRunner.Film(plugin, model, Prompt.Trim(), negative, frames, w, h, reference, Cancelled);
        string stamp = DateTime.UtcNow.ToString("yyyyMMdd-HHmmss-fff");
        string file = $"ari-video-{stamp}.mp4";
        await File.WriteAllBytesAsync(Path.Combine(ScratchpadFolder, file), mp4, Cancelled);
        string note = $"[saved: {file}] Not shown to the user yet. This is one frame from the middle of the clip ({frames} frames, {w}x{h}). " +
                      $"Check it against \"{Prompt.Trim()}\"; if it fits, show the clip with deliver_file path=\"{file}\".";
        return still.Length > 0 ? ReturnImage(still, "image/png", note) : note;
    }

    public override string OnError(Exception error) => $"Error: making the video failed: {error.Message}";
}
