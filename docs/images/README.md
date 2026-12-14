# README screenshots

The two Servers images come from the development build on Windows, rendered directly by Avalonia's headless platform with Skia and the bundled Inter font. The desktop and local API run against disposable fixtures with dummy Steam and game adapters. To refresh these images, set `WYRM_TEST_SCREENSHOTS` to an empty temporary directory and run `dotnet test tests/Wyrmwatch.Desktop.Tests -c Release --filter FullyQualifiedName~CreateImportEditBackupRestoreAndRemoveKeepServersIsolated`. Inspect the two server frames for legibility and personal data before copying them here.

Resources and Automation are older native Windows client-area captures from Wyrmwatch 0.2.3. Any installation paths in those images belong to temporary fixtures. No real world or credentials are shown.

- [servers-dark.png](servers-dark.png): Servers workspace in the dark theme.
- [servers-light.png](servers-light.png): the same stopped-server layout in the light theme.
- [resources.png](resources.png): the stopped server's resource guidance, with no invented samples.
- [automation.png](automation.png): game updates, maintenance window, backup frequency and retention, all disabled by default.

For native Resources and Automation captures, prepare only disposable profiles under a new temporary root, with separate installation/save and backup folders. Set the fixture workspace's theme, disable close-to-tray and all automatic actions, then run the packaged app with `--data-dir <fixture-workspace>`. Never point it at an existing installation or click Start, Create, Import or Restore. Capture the owned app window after its profiles have been observed as stopped. Navigate only to Resources and Automation. Use a 1240 x 960 client area for Resources and 1240 x 1100 for Automation so its Save control also fits. Close each app normally afterward.

The older captures used native `PrintWindow` on the verified app window. Review every image for legibility, clipped controls, secrets and unrelated private paths before committing. Update the provenance caption in the root README when refreshing the images. These screenshots do not establish real-game compatibility, screen-reader coverage or every DPI setting.
