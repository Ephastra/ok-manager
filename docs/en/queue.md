# Queue and Run Targets

## Run queue

By default, Start Queue runs the queued projects in card order. Projects completed in the queue today are skipped.

- **Open UI** opens the app for setup. Custom scripts show **Launch**. Both use the child session when selected and the main desktop otherwise. Hover over the button to check where the app will open.
- **Run task** runs the selected task on the chosen desktop, child session or emulator. Multiple targets run in the order shown. Manual runs leave today's queue progress unchanged.
- **In queue** controls participation in manual and scheduled queues. With the switch off, you can still choose tasks and targets. Changes save automatically.
- Queued projects always stay at the top of the list; drag cards to reorder them within their group.

### March 7th Assistant

Use **Open UI** to complete first-run setup. Open the task dropdown on the project card to load the tasks supported by your installed version and connection mode through the [March 7th Assistant CLI](https://github.com/moesnow/March7thAssistant/blob/main/assets/docs/Agent.md). Choose the default full run or an individual task such as Daily Training. Manual and queued runs share your selection.

Choose **Full run** and set **Account** to **Rotate all accounts** for the equivalent of `main --account all`. Manual and queued runs share the account selection.

- **Automatic (M7A settings)** keeps the existing behavior. OK-Manager adds `--account all` when it detects rotation in the configuration for a supported task.
- **Current login** uses the account logged into the game and omits `--account`, even when rotation is configured.
- **Rotate all accounts** runs only accounts marked for rotation in March 7th Assistant. You can also choose a specific account, including one outside the rotation.

To rotate or select accounts, choose the local client, add accounts and enable rotation in March 7th Assistant. Opening the account list refreshes it using `m7a.exe --status`. OK-Manager checks explicit account selections again before launch. If the account is missing, the task is incompatible or account status is unavailable, it reports the problem and skips that project.

If a selected task becomes unavailable, OK-Manager keeps your selection and asks you to choose again. If the list fails to load, check for `m7a.exe` in the installation folder, update March 7th Assistant if needed and reopen the dropdown.

### Run targets

| Run target | What it means |
|---|---|
| Main Desktop | Runs on your current desktop, as if you started it yourself; it uses the mouse and screen |
| Child Session | Runs on a separate desktop on the same PC, so you can keep using yours; see [Child Session](child-session.md) |
| Emulator | Runs on a MuMu Player or LDPlayer instance; MAA can run on several ticked instances in turn; see [Android emulators](#android-emulators) |

### Run timeout

Click the down arrow beside **Run task** and choose a timeout on the left (1 hour by default, from 15 minutes up to 12 hours or no timeout). On timeout the project's process tree is terminated, the project is marked failed and skipped, and the queue moves on, so one stuck project cannot block the rest.

## Scheduling

Automatic runs and the power action are set on the "Scheduling" page; the queue bar shows a one-line summary and a link to it.

| Setting | What it does |
|---|---|
| Run every day | One time of day (in 10-minute steps), switched on or off. When OK-Manager is closed, a Windows scheduled task starts it a few minutes before the run. A run missed because the PC was off or asleep runs once as soon as you are back in Windows; if a project is running on its own at that time, the queue starts when it ends |
| When OK-Manager starts | Start with Windows, and running the queue after the app starts or after the PC has been idle for 15 minutes (at most once a day) |
| Wake this PC | Wakes the PC from sleep or hibernation a few minutes before each scheduled run. Windows wake timers must be allowed; the page shows whether they are and can turn them on. A PC that is shut down cannot be woken |
| After the queue finishes | Do nothing, sleep, hibernate or shut down, after a countdown you can cancel. It can be limited to automatic runs, so a queue you start yourself never turns the PC off |

### Parallel execution

In **Scheduling**, turn on **Parallel execution** and select two or three environments. This applies to the next manual or automatic queue. Each environment runs one project at a time in card order. All emulator instances share one queue.

For example, set ALAS to an emulator and OK-WW and OK-AP to the child session. Select **Emulators** and **Child Session**. OK-Manager connects the child session first, then runs OK-WW followed by OK-AP while ALAS runs. If ALAS starts the emulator itself and its target is Main Desktop, select **Main Desktop** instead of **Emulators**.

A project with multiple targets reserves all its environments and runs its targets in the configured order. Projects with any unchecked environment run sequentially after the parallel projects finish. Queue result notifications and power actions wait for all projects to finish.

## Tray and startup

- **Tray icon**: closing the window minimizes the app to the tray, where you can show the window, start or stop the queue, or exit.
- **Start with Windows**: on by default; turn it off in "Settings".

## Android emulators

The "Emulators" page detects MuMu Player and LDPlayer instances. Click "Scan & Refresh" after adding one. MAA can run on several instances in turn.

**BAAH** — Open the GUI and save an Android configuration. Put BAAH immediately after MAA and select the same emulator instance on both cards. OK-Manager keeps it running, waits for ADB, then runs the most recently saved configuration. It restores BAAH’s connection and emulator settings afterward and only closes instances it started. Choose **Main Desktop** for Steam or to use BAAH’s own connection settings.

**M9A (MFAAvalonia)** — Open the GUI and save one profile per emulator with its ADB serial and tasks. When OK-Manager starts the emulator, set M9A’s pre-launch action to **None**. For multiple emulators, leave the queue profile at its default. Each target needs one matching profile. If several profiles share one address, select a specific profile by name. A missing or ambiguous match stops that target. Select **Main Desktop** instead to let M9A choose its own device.

## Run reports

Each run can produce a report with screenshots that marks frozen screens, stalled logs, and errors. Reports keeps 7 days of history by default. Settings can extend this to 90 days. Each project keeps up to 20 reports with screenshots.

After running tasks finish, use “Clean up reports” to remove all reports or those older than 3 days, 7 days or one calendar month. Confirmation permanently removes matching history and screenshots. Completed scheduled tasks still count for the day.
