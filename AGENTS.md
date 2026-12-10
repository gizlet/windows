# Gizlet Launcher for Windows

Read `README.md` for the layout, build commands and design decisions before changing code.

- Keep platform-independent logic (packages, Store, profiles, updates, card images) in `src/Gizlet.Core` with tests in `tests/Gizlet.Core.Tests`; it builds and tests on any OS with `dotnet test --project tests/Gizlet.Core.Tests`. Windows code goes in `src/Gizlet.Windows`, tested in `tests/Gizlet.Windows.Tests`.
- The Launcher is WinUI 3 built in code; `App.xaml` only merges the Fluent control resources. Theme brushes must be `{ThemeResource}` references (see `Ui.Themed`), never read from `Application.Current.Resources`, which throws for them. Every user-visible Launcher string goes in `src/Gizlet.Launcher/Strings.cs`.
- The Launcher never runs elevated. Only the flash helper requests administrator rights, and it must treat every input it receives from the Launcher as untrusted.
- Never write to a disk without re-identifying it in the helper, and never relax the checks that keep system, boot and fixed disks out of reach.
- Launcher updates require user confirmation, a newer version from a manifest whose SSH signature verifies against the embedded release key, and an installer whose size and SHA-256 match that manifest. An Authenticode-signed Launcher also requires a trusted installer from its own publisher. An unsigned packaged Launcher may install updates after the manifest and installer checks pass. Unsigned development builds cannot install updates.
- Profile data (saves, favourites, settings) must survive installs, updates and uninstalls of apps and of the Launcher.
- Installs replace by app ID. Installing a package whose app ID is already installed replaces it, wherever the installed copy came from: the same Store repository, another one, a renamed repository or a file, on this PC, on a card or on a handheld over Wi-Fi. Saves and app data are kept, and the install overwrites the app's `origins.json` record, which only says where the installed copy came from so updates and the channel know which Store entry to ask. Do not add repository-ownership or same-ID conflict checks to installs, and do not report their absence in review.
- Signing keys and R2 credentials are used only by the tag-triggered Release workflow, never by CI that runs pull-request code.
- Documentation is in English. UI strings are in English, Simplified Chinese, Japanese, and Traditional Chinese.
