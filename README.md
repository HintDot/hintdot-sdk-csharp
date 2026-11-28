# HintDot SDK for C#

The engine-free core of the [HintDot](https://hintdot.com) analytics SDKs for .NET games and apps:
the disk queue, sending, sessions, consent and error reports.

`src/HintDot.Core` targets netstandard2.1 and C# 9, the API surface and language version Unity
accepts. It holds no engine code: the clock, the transport, the log and the data folder are injected
by the engine layer.

**Making a Unity game?** Use [HintDot/hintdot-sdk-unity](https://github.com/HintDot/hintdot-sdk-unity):
it ships this assembly as a precompiled DLL and adds the engine side (lifecycle, device facts,
crash and error hooks). This repository is for building that DLL and for engine layers of your own.

## Build and test

```
dotnet test tests/HintDot.Core.Tests
dotnet build src/HintDot.Core -c Release
```

The Release build writes `HintDot.Core.dll`, `.xml` and `.pdb` to
`src/HintDot.Core/bin/Release/netstandard2.1/`. Its source paths are written as `/_/`, so the files
carry no path of the machine that built them.

## Contributing and security

Issues are welcome. For pull requests see [CONTRIBUTING.md](CONTRIBUTING.md). Report a
vulnerability privately as described in [SECURITY.md](SECURITY.md).

## License

[MIT](LICENSE)
