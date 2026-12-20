# SplashDown Decisions

## Project Identity
- Name: SplashDown (Rebuild of Wakey)

## AI & Cloud
- AI Provider: Gemini 4 Helium (Cloud)
- No local LLMs. "Local" means offline macro bot + SettleWatcher + Screen Mapper.
- Removed Hugging Face auditor (caused delays).

## Architecture Rules
- Stack: WinUI 3 + .NET 8
- No raw shell execution from the model (use structured actions).
- Use SettleWatcher to prevent screenshot spam.
- API keys entered in-app, not in .env files.