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

[GPL-3.0-only](LICENSE)
