# WSCrafter

WSCrafter is a GameHelper plugin for Path of Exile 2 waystone crafting.

It helps locate crafting currency, plan selected inventory slots, and automate the basic waystone crafting flow:

- Use Orb of Alchemy on normal or magic waystones.
- Use Exalted Orbs on rare waystones until the target explicit mod count is reached.
- Use a Vaal Orb as the final step.
- Skip waystones that have already had a Vaal attempt during the current run.

## Timing and troubleshooting

Start with the currency tab and inventory open. WSCrafter takes an inventory
snapshot during the countdown. Once crafting starts it checks the current stack
and selected waystone directly. It processes all Alchemy targets, then Exalted,
then Vaal. The step delay is the minimum wait before checking the result of a
click. The click delay controls the gap from selecting an orb to applying it.

Open **Recent crafting events** in WSCrafter settings for the last 12 events.
WSCrafter batches the full trace into `logs/plugins.log` under `[WSCrafter]`.
Each event shows milliseconds from the start of the run, including the countdown.
Look for click and confirmation times, result checks, scan counts and the reason
the run ended. **Show debug info** also shows the active phase and scan mode.

The inventory overlay uses short labels to fit adjacent slots. Red indicates
missing currency and a number after Ex is the current explicit mod count.
Losing focus, opening settings or changing targets stops the run. An unconfirmed
Alchemy or Exalted click stops the run so you can inspect the slot before
restarting. An unconfirmed Vaal click skips that slot for the rest of the run.

## Development

Place this repository under `Plugins/WSCrafter` inside a GameHelper checkout, then build:

```powershell
dotnet build .\Plugins\WSCrafter\WSCrafter.csproj -c Release --no-restore
```

The project references `GameHelper` and `GameOffsets` from the parent checkout.

Release builds also generate `bin/PluginRelease/WSCrafter.zip` and
`bin/PluginRelease/plugin.json`. Publish both files as assets on a GitHub release
whose tag matches the project version (for example, `v0.0.3`). GameHelper's
GitHub installer reads the manifest and installs the ZIP from the latest release.
