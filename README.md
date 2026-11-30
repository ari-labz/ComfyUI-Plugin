# ComfyUI plugin for ARI

Lets Ari generate pictures with Stable Diffusion through [ComfyUI](https://github.com/comfyanonymous/ComfyUI).

- **Managed (default):** installs ComfyUI natively in `~/comfyui` with its own Python environment, starts it on the first picture and stops it after a while unused, so it doesn't hold memory your language models need. Native rather than Docker because a container on a Mac can't use the GPU. An existing `~/comfyui` install and its models are reused.
- **Use my own ComfyUI:** draws on a ComfyUI already running elsewhere (another machine, say). The plugin never starts or stops it.

The plugin only switches on when there is an image model to draw with. Without one its status says what to do: put a `.safetensors` checkpoint in `models/checkpoints`, or paste a Hugging Face link in **Model to download** and press **Download model** (only `.safetensors` from Hugging Face are fetched).

## Tools

- `generate_image`: text-to-image, or img2img from a picture in the conversation. The picture goes to Ari first, so she checks it against what she asked for before anyone sees it.
- `present_image` (built into ARI) then shows it in the app, or sends it as an attachment on Discord.
- `generate_video`: a short clip (1-5 s, no sound) with a Wan model, from text or a starting picture. Ari checks a still from the middle, then sends the MP4 with `deliver_file`.

## Models

Ari can choose the model for each picture. List them in `models.json` in the plugin's folder: the first is the default, and each note tells Ari what the model is good at.

```json
[
  { "name": "anime", "file": "someAnimeModel.safetensors", "family": "sdxl", "about": "anime and characters; tag prompts" },
  { "name": "photo", "file": "somePhotoModel.safetensors", "family": "sdxl", "about": "photorealism; tag prompts", "steps": 30, "cfg": 5, "sampler": "dpmpp_2m karras" }
]
```

Without the file, every installed checkpoint is offered, with the Image model setting as the default. Families: `sdxl` and `pony` (one checkpoint file), and `flux`, `qwen`, `qwen-edit` and `wan` (video), which also name their text encoder (`clip`, plus `clip2` for FLUX) and `vae`. Those load `.gguf` files through the [ComfyUI-GGUF](https://github.com/city96/ComfyUI-GGUF) add-on, installed in ComfyUI's `custom_nodes`.

## Settings

Image model, steps, picture size, prompt strength (CFG), sampler and scheduler, how long to keep ComfyUI loaded, and **Always avoid**: tags added to every negative prompt, which only the owner can have lifted for one picture. ComfyUI's output goes to `comfyui.log` in its folder.

Needs ARI 0.14.0 or later.

## Packing

`python3 pack.py <version>` writes `comfyui.ari`.
