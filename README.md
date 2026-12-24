# FlyBrainTrauma

FlyBrainTrauma gives each crew bot in Barotrauma its own simulated fruit fly brain. The flies are angy.

## Usage

You'll need Barotrauma 1.15.41.0 and Python 3.11+.

1. Close the game and server. Back up your campaign and bot memories.
2. From the extracted release run .\Install.ps1 on Windows or sh install.sh on macOS/Linux.
3. Enable FlyBrainTrauma under Mods and host a round.
4. Run the following in the client console.

~~~
fbt bind all
fbt debug hud
fbt debug jobs
~~~

<details>
<summary>Building from source</summary>

The source includes CCMath, GoogleTest, Google Benchmark and metal-cpp. CMake verifies their SHA-256 checksums before unpacking them. You'll need Clang with C++23 support, CMake 3.28+, Ninja, the .NET 8 SDK, and the .NET 10 runtime.

Set FBT_GAME_DIR to the folder containing Barotrauma.dll and DedicatedServer.dll.

**macOS x64** requires macOS 27, Xcode 27, and the Metal toolchain. Apple silicon also requires Rosetta and x64 .NET.

~~~sh
python3 -IB tools/ci/build.py --target macos-x64 --game-dir "$FBT_GAME_DIR" --out out/mac
~~~

**Windows HIP** requires clang-cl, lld-link, the Visual Studio C++ x64 build tools, and the Windows SDK. Set FBT_HIP_COMPILER if the default clang++ lacks AMDGPU support.

~~~powershell
python -IB tools/ci/build.py --target windows-x64-hip --game-dir "$env:FBT_GAME_DIR" --out out/hip
~~~

</details>

<details>
<summary>Publishing to the Steam Workshop</summary>

Run **Publish to Steam Workshop** from main in GitHub Actions. Select at least one platform. Windows and macOS are checked by default. Linux is optional. Each upload replaces the combined Workshop item with just the selected platforms.

The selected jobs build and upload their packages in parallel. If Steam interrupts a download because another runner signed in, the affected jobs resume one at a time. All selected jobs must succeed before publication.

The Workshop workflow skips tests and verifies the package contents and checksums. CI still runs the tests. An immutable GitHub Release includes separate packages for the selected platforms. Windows and Linux each get x64 CPU and HIP packages. The Workshop item uses HIP with CPU fallback. Both Mac packages use Metal and build against the x64 game assemblies. The x64 game uses the x64 library under Rosetta. The ARM64 package requires an ARM64 game.

By default, the workflow uploads **FlyBrainTrauma (main)** as unlisted and skips GitHub Releases. The run number gives each build a version. For example, run 1 on 0.1.7.3 produces 0.1.7-main.1. Barotrauma and the assemblies use 0.1.7.32769. The fourth number is 32768 plus the run number.

For a stable release, tag the main commit with its project version (v0.1.7+rev.3 for 0.1.7.3) and select **immutable_release**. The workflow checks the tag, stages the reviewed files in a draft, verifies their checksums and publishes a public, immutable GitHub Release. It then uploads **FlyBrainTrauma** to Steam. Steam defaults to **unlisted** even on updates. Only a tagged release can be **listed**.

Restrict the **steam-workshop** environment to main and set a required reviewer. Add these environment secrets.

- **STEAM_USERNAME** is the login name of the Steam account that owns Barotrauma and the Workshop item.
- **STEAM_CONFIG_VDF** is the Base64 encoding of that account's authorized SteamCMD config/config.vdf. Follow [Valve's CI login instructions](https://partner.steamgames.com/doc/sdk/uploading?l=english) and refresh the secret if the login expires.
- **STEAM_MAIN_WORKSHOP_ID** is the numeric ID of FlyBrainTrauma (main).
- **STEAM_WORKSHOP_ID** is the numeric ID of the stable FlyBrainTrauma item.
- **RELEASE_SETTINGS_TOKEN** is only needed for tagged releases. Use a fine-grained GitHub token for this repository with read-only Administration access to [check release immutability](https://docs.github.com/en/rest/repos/repos#check-if-immutable-releases-are-enabled-for-a-repository).

On macOS, launch SteamCMD from its own directory with a separate home so the config only contains the build login.

~~~sh
login_home=$(mktemp -d) && HOME="$login_home" bash ./steamcmd.sh +login "$STEAM_USERNAME"
~~~

After signing in, run **info** and **quit** in SteamCMD. In the same shell, use the file at "$login_home/Library/Application Support/Steam/config/config.vdf" for STEAM_CONFIG_VDF.

For the first upload of each item, leave that item's ID unset and select **Create**. Review the listing in the run summary and the notes and files in workshop-review before approving publication. Save the new ID from [your Workshop files](https://steamcommunity.com/my/myworkshopfiles/?appid=602960) in the corresponding secret. If an upload fails, check there before creating another item. GitHub build artifacts follow the repository's visibility.

</details>

[GPL-3.0-only](LICENSE)
