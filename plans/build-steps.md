# Build Steps

Commands assume the working directory is the repo root
(`c:/Users/Chris/Desktop/Work_in_Progress/simulAudio`).

## 1. Clean prior outputs

```bash
rm -rf publish installer
```

## 2. Publish framework-dependent Release

```bash
dotnet publish SimulAudio/SimulAudio.csproj \
  -c Release -r win-x64 --self-contained false -o publish
```

Verify the output is clean:

```bash
ls publish
```

Expected files (~13): `SimulAudio.exe`, `SimulAudio.dll`, six `Naudio.*.dll`,
`SimulAudio.runtimeconfig.json`, `SimulAudio.deps.json`, `SimulAudio.pdb`.

## 3. Compile the installer

```bash
"/c/Program Files (x86)/Inno Setup 6/ISCC.exe" SimulAudioInstaller.iss
```

Verify:

```bash
ls -la installer
```

Expected: a single `SimulAudio-Setup.exe` (~2.3 MB).

## Notes

- Do **not** run `Publish-Release.bat` or `Build-Installer.bat` from a
  non-interactive shell — they end with `pause` and will hang. Both
  wrap the same commands above.
- A running `SimulAudio.exe` (from a previous test run or debugger
  session) will lock `publish/SimulAudio.exe` and cause the publish
  step to fail with MSB3026/MSB3027. Close it first.
- The installer uses Inno Setup 6 — install from
  https://jrsoftware.org/isdl.php if not already present.
