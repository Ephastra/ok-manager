# Queue and Run Targets

## Run queue

Click "Start Queue" to run the queued projects in card order. Projects already completed today are skipped. Each card has its own task and run target, and you can drag cards to reorder them.

- **Run timeout**: pick a per-project timeout from the dropdown on the project card (defaults to 1 hour, from 15 minutes up to 12 hours or no timeout). On timeout the project's process tree is terminated, the project is marked failed and skipped, and the queue moves on — so one stuck project cannot block the rest.

- **Scheduling tab**: automatic runs and the power action are set on the **Scheduling** page (the queue bar shows a one-line summary and a link to it):
  - **Run every day**: one time of day (in 10-minute steps), switched on or off. When OK-Manager is closed, a Windows scheduled task starts it a few minutes before the run. A run missed because the PC was off or asleep runs once as soon as you are back in Windows; if a project is running on its own at that time, the queue starts when it ends.
  - **When OK-Manager starts**: Start with Windows, and running the queue after the app starts or after the PC has been idle for 15 minutes (at most once a day).
  - **Wake this PC**: wakes the PC from sleep or hibernation a few minutes before each scheduled run. Windows wake timers must be allowed; the page shows whether they are and can turn them on. A PC that is shut down cannot be woken.
  - **After the queue finishes**: do nothing, sleep, hibernate or shut down, after a countdown you can cancel. It can be limited to automatic runs, so a queue you start yourself never turns the PC off.
- **Tray icon**: closing the window minimizes the app to the tray, where you can show the window, start or stop the queue, or exit.
- **Start with Windows**: on by default; turn it off in "Settings".

## Child session

A child session is a separate desktop on the same PC, so scripts can run there while you keep using yours.

1. Open the "Child Session" page and click "Check Environment".
2. If the environment is not ready, click "One-Click Repair".
3. Once it passes, click "Connect".
4. Click "Show Preview" to see what is happening inside.

Every project except M9A, MaaFgo, MRA, NKAS, ALAS and BAAH can run in a child session. MAA can use the child session when it runs the Arknights PC client (OK-Manager finds Arknights.exe installed by the Hypergryph Launcher and fills it into MAA's startup settings so MAA opens the game; if it is not found, select it in MAA).

### Signing in to the child session { #signing-in-to-the-child-session }

The child session is a second Remote Desktop session on this PC, signed in with your current Windows account. The first time you connect, Windows shows a credentials window with your user name already filled in: enter your password. Tick "Remember my credentials" to save the password in Windows Credential Manager, so later connections sign in on their own.

Enter your **account password**, not your Windows Hello PIN, fingerprint, or face.

**Local account**: enter the password you use to sign in to Windows. If the account has no password, Windows does not let it sign in over Remote Desktop, and OK-Manager asks what to do:

- Recommended: set a password in "Windows Settings → Accounts → Sign-in options → Password", then connect again.
- Or click "Allow and Connect" to have OK-Manager turn off the Windows policy "Accounts: Limit local account use of blank passwords to console logon only". This lowers security: other devices on your network may be able to sign in to the account without a password. You can turn it back on with "Block Passwordless Remote Sign-In Again" on the "Child Session" page.

**Microsoft account** (you sign in to Windows with an email address): enter your Microsoft account password, the one you use on outlook.com and other Microsoft sites. If you only ever sign in with a PIN and the password keeps being rejected:

1. Open "Windows Settings → Accounts → Sign-in options" and turn off "For improved security, only allow Windows Hello sign-in for Microsoft accounts on this device".
2. Sign out. On the lock screen, click "Sign-in options", choose the password, and sign in once with your Microsoft account password.
3. Go back to OK-Manager and connect the child session again.

If you made your Microsoft account passwordless (removed its password on the Microsoft account website), add a password back first, or use a local account instead.

**Work or school account**: enter that account's password.

**Changed your password?** OK-Manager clears a saved password that stops working and asks again on the next connection. If it still keeps failing with the old password, open "Control Panel → Credential Manager → Windows Credentials", remove `ok-script/child-session/localhost` and `TERMSRV/localhost` (if present), and connect again.

## Android emulators

The "Emulators" page detects MuMu Player and LDPlayer instances. Click "Scan & Refresh" after adding one. MAA can run on several instances in turn.

## Run reports

Each run can produce a report with screenshots that marks frozen screens, stalled logs, and errors. The "Reports" page keeps the last 7 days. You can turn reports off in "Settings".
