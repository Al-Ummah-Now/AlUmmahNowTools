# Import scale benchmark

Use a Release build and a local synthetic fixture. The generated folder contains six files per video. Video payloads are short unique strings. The scanner only inspects names and metadata, so no video codec is required.

```sh
scripts/fetch-core.sh
dotnet build benchmarks/ImportScale -c Release
runner=benchmarks/ImportScale/bin/Release/net9.0/ImportScale.dll
fixture=$(mktemp -d)
for count in 1000 10000 30000; do
  dotnet "$runner" fixture "$fixture/$count" "$count"
  dotnet "$runner" scan "$fixture/$count"
done
dotnet "$runner" upload "$fixture/1000"
```

Run each benchmark in a new process. Fixture creation is outside the measured scan. Peak working set and estimated managed bytes are sampled every 10 ms. The retained managed reading keeps the result alive during a full collection.

The mock upload run queues 1,200 items and processes 64 of them in three upload slots. Each upload makes 16 synchronous checkpoints and waits 2 ms per simulated chunk. Each run measures local queue overhead under simulated network delay.

For a desktop measurement, build the app for `net9.0-desktop`, then launch that build with `TOOLS_DEMO=1 TOOLS_DEMO_PAGE=import TOOLS_DEMO_UPDATE=none TOOLS_DEMO_IMPORT_SCROLL=end` and `TOOLS_DEMO_IMPORT_FIXTURE` set to the generated folder. The app prints the elapsed time from the page's loaded event to the first layout and the process memory at that point. Add `TOOLS_SCREENSHOT=/absolute/path.png TOOLS_SCREENSHOT_CROP=0` to capture the window and exit. Run the queue benchmark with the default demo import state. Set `TOOLS_DEMO_IMPORT=fixture-review` to open the fixture in Review instead.

The ToolsCore test suite also generates a 1,200-video fixture and verifies scanning, sidecar matching, and recovery from the persisted queue. It runs in the Linux ToolsCore job and in the macOS scanner workflow.
