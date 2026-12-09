# Local image and video generation

Choose **Media and files → Generate images or video** in the composer and expand **Local generation pack**. Select the worker and the files for the mode you want to use. Save the pack paths to reuse them after restart. The app reads the selected files from your machine and runs a local worker.

## Windows Vulkan worker

Extract `sd-master-825c96f-bin-win-vulkan-x64.zip` and keep its DLLs next to `sd-cli.exe`. Select that executable in the inspector. Its Windows Vulkan driver must expose `vulkan0`. The app confirms that device before generation and assigns both diffusion and the VAE to it. The archive SHA-256 is `0b856088d958a88bc0abcd974b2a2e018c1967cd0414fecd4107e2af6e3156ee`. [Pinned release](https://github.com/leejet/stable-diffusion.cpp/releases/tag/master-1202-825c96f)

For a packaged app, pass the local release ZIP to `scripts/Prepare-DiffusionPack.ps1 -Archive <path-to-zip>` before publishing. The script verifies the archive and stages the CLI, its DLLs and its component licenses. A packaged worker appears automatically in the inspector. Select the model files separately.

## Pack files

| Mode | Local files | Output | Hardware planning estimate |
| --- | --- | --- | --- |
| Text to image and image to image | A full Stable Diffusion 1.5 checkpoint in SafeTensors or GGUF format. For image to image, select a PNG or JPEG under 32 MB. | 512 × 512 PNG | 6 GB VRAM, 16 GB RAM and 5 GB of disk space |
| Text to video | Wan 2.1 T2V 1.3B FP16, UMT5-XXL GGUF text encoder, Wan 2.1 VAE and `ffmpeg.exe` with the libx264 encoder | 832 × 480, 33 frames at 16 FPS, about two seconds. The worker writes an AVI and FFmpeg encodes the MP4 preview and export. | 8 GB VRAM, 24 GB RAM and 10 GB of disk space |

These are starting estimates. The display driver and other applications affect the available GPU memory.

- Stable Diffusion 1.5 full checkpoint options include the 4.27 GB `v1-5-pruned-emaonly.safetensors` and the 1.57 GB Second State `stable-diffusion-v1-5-pruned-emaonly-Q4_0.gguf`. [Upstream image instructions](https://github.com/leejet/stable-diffusion.cpp/blob/825c96f/docs/models/sd.md) · [SafeTensors](https://huggingface.co/stable-diffusion-v1-5/stable-diffusion-v1-5/blob/main/v1-5-pruned-emaonly.safetensors) · [GGUF](https://huggingface.co/second-state/stable-diffusion-v1-5-GGUF/blob/main/stable-diffusion-v1-5-pruned-emaonly-Q4_0.gguf)
- The Wan path follows the upstream component layout for the 1.3B text-to-video model. The verified setup uses the 2.84 GB FP16 checkpoint, 2.86 GB Q3_K_S encoder, and 254 MB VAE. [Upstream Wan instructions](https://github.com/leejet/stable-diffusion.cpp/blob/825c96f/docs/models/wan.md) · [Wan checkpoint](https://huggingface.co/Comfy-Org/Wan-2.1/blob/main/split_files/diffusion_models/wan2.1_t2v_1.3B_fp16.safetensors) · [UMT5 Q3_K_S encoder](https://huggingface.co/city96/umt5-xxl-encoder-gguf/blob/main/umt5-xxl-encoder-Q3_K_S.gguf) · [Wan VAE](https://huggingface.co/Comfy-Org/Wan-2.1/blob/main/split_files/vae/wan_2.1_vae.safetensors) · [FFmpeg](https://ffmpeg.org/download.html)

## Run a job

1. Choose a mode, fill in its prompt, and select **Generate**. Image-to-image jobs also use the chosen source image.
2. Start a job when the shared runtime is idle. If chat or another media job is active, the inspector asks you to wait for it to finish. Progress and failures appear in the inspector. **Cancel job** or Esc interrupts generation. The image limit is 10 minutes and the video limit is 30 minutes.
3. Select a completed job to see the image or play the clip. **Export** opens a save dialog. Successful outputs are retained under `media-results` in the app's data directory and remain available in generation history after restart. If you start a job from an existing chat turn, you can also reopen its latest result from that turn.
