# Setting up voice (`/speech`) for a user

Voice runs through one of two backends (DOCS.md `### speech`). The easy path for local voice: tell the user to run
`/speech local`. The first time, it runs a guided setup (optional read-only hardware scan, a recommended stack, the
narrator choice) and can run a speech server for them in Docker (`speech.local.server`; one shared container
`mux-speaches` per machine, started on demand, reused by every Mux). `/speech setup` re-runs it. Only write the
`speech` block by hand when they ask you to or need something the setup does not cover (read DOCS.md `### speech`
first; keep their other keys):

1. **Ask what they want**: hosted (best fluency, needs an account) or local (private, free, needs a capable machine);
   whether they will talk over speakers (then `duplex: false` or headphones) and whether to block any commands by voice
   (`blockedCommands`). Mux never locks voice to one vendor.
2. **Hosted realtime** (`"backend": "realtime"`): any server that speaks the OpenAI Realtime API. Use an existing
   `llmProviders` entry (`provider`), or a direct `endpoint` + `apiKeyEnvVar` (+ `headers` for Azure). Examples: OpenAI,
   Azure OpenAI, xAI, OpenRouter, LiteLLM, or the CLIProxyAPI sidecar with a Codex login. Set `model` to their realtime model.
3. **Local** (`"backend": "local"`): three parts the user chooses, each any OpenAI-compatible server:
   speech-to-text (`/audio/transcriptions`), text-to-speech (`/audio/speech`, raw PCM), and a narrator chat model.
   Check their hardware read-only first (GPU + VRAM, RAM, CPU, OS) and suggest:
   - **No/small GPU or laptop**: speaches on CPU (faster-whisper small/distil + Kokoro or Piper); narrator = a small
     hosted model or a small local model. Expect ~2 s replies.
   - **8-16 GB VRAM**: speaches CUDA (or a whisper server + Kokoro-FastAPI on GPU); narrator = a local small/medium
     model in llama.cpp/Ollama, or hosted. Leave VRAM for the narrator if it is local.
   - **Apple Silicon**: local servers with Metal/MLX builds where available.
   Keep `narratorReasoning: "none"` (thinking adds seconds to every reply). Tune `endOfTurnMs` (lower = snappier) and
   `vadThreshold` (raise in noisy rooms). Downloading or starting servers is the user's call: ask before doing it.
4. Tell them: `/speech local` or `/speech realtime` to start (`/speech live` = the saved backend; works at the main
   menu too), `/speech setup`, `/speech model` (pick the realtime model or the narrator from their provider's
   models), `/speech status`, `/speech off`. Plain dictation with no spoken replies is `/speech dictate` (the old
   `/voice` is gone). By voice they can
   ask what Mux is doing, answer on-screen questions, steer or stop the task, run any slash command (session-ending
   ones ask for a spoken yes) and move in panels like `/resume` and `/history` ("open the third session"). Requests go
   to the agent as soon as they are heard (semantic turn detection waits through pauses); `speech.confirmBeforeSend`
   true makes the voice ask "Ready to send, or anything to add?" first. Replies are one or two sentences; the voice
   stays silent for speech not meant for it.
