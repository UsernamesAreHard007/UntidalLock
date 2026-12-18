# UntidalLock (AuroraPatch mod)

**Targets Aurora C# 3.3.1.** (Hard-coded to 3.3.1 obfuscated member names; will not load on older builds if those internal names change.)

Adds a queueable **Remove Tidal Lock** fleet order that lets you remove the tidal lock from a planet or moon using a fleet equipped with a **Tractor Beam** and **2,500,000 litres of fuel**.

| Feature | Behavior |
|---|---|
| **Fleet Order** | Queueable **Remove Tidal Lock** order (ID `5000`, like *Stabilise Lagrange Point*) offered when targeting a tidally locked body or colony with a Tractor Beam fleet |
| **Fuel Cost** | Consumes **2,500,000 L** of fuel drained across the orbiting fleet's ships |
| **Result** | Clears the body's `TidalLock` flag and sets its displayed day length to **24 hours** |
| **Event Logging** | Logs completion to fleet history and the event log (without pausing the game), or cancels with *Orders Not Possible* / *Insufficient Fuel* if conditions aren't met |
| **Persistence** | Writes the unlock and fuel changes directly to `AuroraDB.db` and keeps unlocked bodies from being re-locked when the System Body screen recalculates physics |

> [!CAUTION]
> **Do not report bugs on a modded save file.** Never submit bug reports to the Aurora developer using a save file created or played with this (or any other) mod installed.

## What problem it solves

In vanilla Aurora, tidally locked planets and moons carry permanent colony cost and population limit penalties unless you edit the body in Spacemaster mode. This mod adds a balanced, in-universe fleet action—requiring a Tractor Beam ship and a substantial fuel expenditure—so you can spin up tidally locked worlds through normal fleet orders.

## Install

1. Ensure **AuroraPatch** is already installed in your Aurora folder (providing `AuroraPatch.exe` and `0Harmony.dll`).
2. **Back up `AuroraDB.db`** before installing, as this mod writes unlock and fuel changes directly to the database[cite: 11].
3. Download the release `.zip` and extract it into `<Aurora>\Patches\` so that `UntidalLock.dll` sits inside `<Aurora>\Patches\UntidalLock\`[cite: 11, 13].
4. Launch Aurora via `AuroraPatch.exe` and check `AuroraPatch.log` to confirm the fuel requirement, day length, fleet order, and DB persistence are all enabled.

## Building from source

If you prefer to compile the mod yourself (or adjust the fuel cost and passive unlock settings in `UntidalLock.cs`):

1. Ensure the **.NET Framework 4.8 targeting pack** and **.NET SDK** are installed[cite: 11, 13].
2. *(Optional)* Edit the tuning knobs at the top of `UntidalLockLogic` in `UntidalLock.cs`:
   - `RequiredFuel` (default `2500000m` litres of fuel)
   - `DisplayedDayLength` (default `24.0` hours, display only)
   - `PassiveUnlockEnabled` (default `false`; set to `true` to also allow automatic unlocking for a Tractor Beam fleet sitting in orbit with enough fuel)
3. Open a terminal in the project folder and run:
   ```powershell
   dotnet build -c Release -p:AuroraRoot="C:\Path\To\Aurora"