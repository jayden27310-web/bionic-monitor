# Bionic Monitor

A native Windows desktop dashboard for monitoring Bionic / llama.cpp server logs and local hardware sensors.

## What it shows
- Generation speed (tokens/second) and generated token count
- Prompt-processing speed and prompt token count
- CPU load and temperature (when exposed by the hardware)
- GPU load and temperature (when exposed by LibreHardwareMonitor)
- System RAM usage
- A live generation-speed history chart

## Build a Windows EXE
This repository builds the Windows app with GitHub Actions.

1. Open the **Actions** tab in this repository.
2. Select **Build Bionic Monitor**.
3. Press **Run workflow** and confirm.
4. When the run finishes, open it and download **Bionic-Monitor-Windows-x64** from Artifacts.
5. Extract the ZIP and run **Bionic Monitor.exe**.

The workflow publishes a self-contained Windows x64 app, so the target PC does not need the .NET runtime installed.

## First launch
The app looks for Bionic logs in:
`%USERPROFILE%\.lmstudio\apps\bionic\server-logs`

If your logs are stored elsewhere, choose the folder using **Choose log folder**.

Keep Bionic running and generate a response so new measurements appear. The app reads the newest `.log` file and parses llama.cpp prompt-evaluation and generation-evaluation lines. Hardware readings depend on what Windows and LibreHardwareMonitor expose; some AMD sensor values may be unavailable on some driver versions.

## Notes
- This is a local monitor; it does not send your prompts or logs anywhere.
- The current chart tracks newly observed log updates during the app session.
- Prompt and generation token rates are read from completed evaluation lines, so they update when Bionic writes those lines to its log.
