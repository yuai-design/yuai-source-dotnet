# `yuai-source-dotnet`

Pure .NET 8 / C# source runtime (P/Invoke bindings to `libyuai`) and typed `ContractSpec` codegen (`yuai-codegen-dotnet`) for [Yuai](https://github.com/yuai-design/yuai).

Zero third-party NuGet dependencies and zero UI toolkit dependencies — pairs cleanly with [`yuai-target-winui`](https://github.com/yuai-design/yuai-target-winui) (WinUI 3), ASP.NET SSR, or Avalonia.

## Codegen

```bash
yuai spec ./Main.yuai | dotnet run --project src/Yuai.Codegen.Dotnet -- --namespace MyApp.Contracts > Contracts.cs
```

## Running the Live P/Invoke Test

```bash
YUAI_LIB_PATH=../yuai/target/debug/libyuai.dylib dotnet run --project tests/Yuai.Source.Tests
```
