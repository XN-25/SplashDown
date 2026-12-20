# SplashDown Agent Rules

SplashDown is a proper Windows desktop app, not a script.

Stack:
- WinUI 3
- .NET
- Windows App SDK
- xUnit tests

Rules:
- Work only on the current task.
- Do not refactor unrelated code.
- Do not edit locked modules unless the task says so.
- Do not add dependencies unless required.
- Do not use .env files.
- API keys will be entered inside the app and stored securely.
- UI must not call AI providers directly.
- Dangerous actions must go through SafetyPolicy.
- Every action must return a result/receipt object.
- Do not delete or disable tests.
- Do not claim done unless dotnet build and dotnet test pass.
- Do not modify the snapshots folder.
- Do not create a GitHub repo unless explicitly told.# SplashDown Agent Rules

SplashDown is a proper Windows desktop app, not a script.

Stack:
- WinUI 3
- .NET
- Windows App SDK
- xUnit tests

Rules:
- Work only on the current task.
- Do not refactor unrelated code.
- Do not edit locked modules unless the task says so.
- Do not add dependencies unless required.
- Do not use .env files.
- API keys will be entered inside the app and stored securely.
- UI must not call AI providers directly.
- Dangerous actions must go through SafetyPolicy.
- Every action must return a result/receipt object.
- Do not delete or disable tests.
- Do not claim done unless dotnet build and dotnet test pass.
- Do not modify the snapshots folder.
- Do not create a GitHub repo unless explicitly told.