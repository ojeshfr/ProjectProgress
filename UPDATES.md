# Flux release updates

## Portable build (implemented)

The dashboard opens without waiting for GitHub. It requests only GET https://api.github.com/repos/ojeshfr/ProjectProgress/releases/latest once at launch. It uses no cookies, user credential, or data from the project/settings. It disallows redirects and limits the complete check to four seconds and 128 KiB. Unavailable, malformed, draft, prerelease, same-version, and older results do not change the UI. Numeric stable tags use vMAJOR.MINOR.PATCH or MAJOR.MINOR.PATCH. The only button opens the hard-coded official release list, on user click. The portable app does not download, unzip, replace, or execute packages. The app remains usable offline. Receiving a newer tag is not proof that an asset is authentic or appropriate for the current machine.

The candidate version is 1.0.1 (assembly/file 1.0.1.0). Set the assembly and public release version together; do not tag a test candidate publicly as a side effect of development.

Verify with build.ps1, test.ps1, and dotnet run --project update-tests/UpdateTests.csproj. QA_UPDATER builds can exercise the actual WPF startup with synthetic transport and a disposable settings path; never ship the QA build.

## Recommended unattended channel: signed MSIX

1. Define a stable package identity/name and Publisher subject matching the actual publisher certificate. Include the native x64 app, Rust helper, resources, Windows Desktop Runtime prerequisites (or a validated self-contained build), and package manifest. Don't reuse a placeholder publisher or expose certificate files/private keys.
2. Build with Microsoft MakeAppx or an equivalent official packaging path; sign the release MSIX via organizational signing/CA-trusted identity, or publish through Microsoft Store. Verify signature and publisher in staging before deployment. Do not import an ad-hoc cert into recipients' trust stores.
3. For direct distribution, host a stable HTTPS .appinstaller URL and version-specific signed package URLs. Use <UpdateSettings><OnLaunch HoursBetweenUpdateChecks="0" ShowPrompt="false" /></UpdateSettings> on the supported schema/Windows versions (2018 App Installer schema and corresponding platform features). Keep UpdateBlocksActivation false/default so updating is not required to start; never set ForceUpdateFromAnyVersion. Change both descriptor and signed package version monotonically. Initial users install via the .appinstaller file, not the portable ZIP; a standalone MSIX or GitHub tag does not establish an update feed. Let Windows Installer stage and atomically activate validated packages; do not implement an in-process file replacement fallback.
4. Verify once on a disposable VM with clean trust and exact Windows support: initial install, higher signed update on launch, no update offline, invalid signature/replaced publisher rejected, no downgrade, data retained, .NET prerequisites, graceful migration from portable, and no double notification in packaged mode (disable the portable notifier for the MSIX build after deciding presentation). Treat signature rejection as a blocking failure; never add trust exceptions.
5. Link only public signed packages and descriptor; a PAT, production signing key, signing charges, hosting changes and publishing are separate decisions. Prefer Store-managed signing/update if that fits distribution.

No MSIX was installed and no production signing identity was used in this candidate. For direct public MSIX installations, Windows must trust the signing certificate; do not distribute an unsigned auto-executing ZIP. A portable updater could only be considered with an offline-protected release signing key and a pinned-key signed manifest, package digest and publisher verification, downgrade prevention, secure staging and rollback. The signed MSIX route avoids maintaining this added attack surface.

Primary references:
- https://learn.microsoft.com/en-us/windows/msix/app-installer/update-settings
- https://learn.microsoft.com/en-us/windows/msix/app-installer/app-installer-file-overview
- https://learn.microsoft.com/windows/msix/package/signing-package-overview
- https://learn.microsoft.com/en-us/windows/apps/package-and-deploy/choose-distribution-path
- https://docs.github.com/en/rest/releases/releases#get-the-latest-release