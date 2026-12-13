## Summary
<!-- Briefly describe what this pull request changes and why. -->

## Verification
- [ ] `powershell -NoProfile -ExecutionPolicy Bypass -File build.ps1` compiles with 0 errors and 0 warnings (`/warn:4 /warnaserror+`)
- [ ] `SecondScreen.exe` deterministic 2-pass SHA-256 parity confirmed
- [ ] Portable ZIP remains strictly under 10 MB
- [ ] `python -B tests\verify_all.py --qr-only` passes (0 BOMs, 0 banned strings/APIs/emojis, 12/12 QR RS == 0)
- [ ] Full hardware verification (`python -B tests\verify_all.py --shot-dir $env:TEMP\ss_verify`) passes with 1 monitor and 0 lingering processes after exit (required for capture, driver, streaming, or UI changes)
- [ ] Documentation updated (`README.md`, `USER_GUIDE.md`, `ARCHITECTURE.md`, or `CHANGELOG.md`) if user-facing behavior changed
