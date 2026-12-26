## Installation

1. Download **`Missum-Setup-<Version>.exe`** and run it (no administrator rights needed).
   Windows may show a SmartScreen warning because the installer is not signed yet:
   choose "More info" → "Run anyway".
2. Choose the scope: **Full** (including speech, image and video generation) or **Base** (chat, web search, media).
3. The installer checks the requirements and offers to install Docker Desktop if it is missing.
4. After copying the files, the installer sets up the complete local AI stack: it downloads the selected
   speech models, builds the Docker images on this PC (Docker pulls the base images
   automatically) and starts the services. Progress and log are shown on the "Local AI stack" page.
   The first setup takes 20 to 90 minutes depending on your internet connection; if it is interrupted,
   running the installer again continues where it stopped.
5. Missum is then ready to use. Only the chat model and, for images and videos, a
   Text-to-Image or Text-to-Video model are chosen and downloaded in Missum's **Model Hub**.
   The installer downloads the native model runtime (Unsloth llama.cpp) that fits your NVIDIA graphics card
   and CUDA driver; Settings → **Unsloth llama.cpp** updates it to the newest Unsloth build.
   With image and video generation selected it also downloads the stable-diffusion.cpp runtime. An update from an older
   version removes the former Docker service for images together with its Z-Image models.

### Requirements
- Windows 10 (2004) or Windows 11, x64
- Docker Desktop with the WSL2 backend (Linux containers); the installer can install it with winget
- NVIDIA graphics card with a current driver
- about 49 GB of free disk space with the full installation (chat, Text-to-Image and Text-to-Video models not included)
