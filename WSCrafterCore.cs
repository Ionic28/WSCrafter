namespace WSCrafter
{
    using System;
    using System.Collections.Generic;
    using System.Diagnostics;
    using System.Drawing;
    using System.IO;
    using System.Linq;
    using System.Numerics;
    using System.Reflection;
    using System.Runtime.InteropServices;
    using System.Text;
    using ClickableTransparentOverlay.Win32;
    using GameHelper;
    using GameHelper.Plugin;
    using GameHelper.RemoteEnums;
    using GameHelper.RemoteObjects.Components;
    using GameHelper.RemoteObjects.States.InGameStateObjects;
    using GameOffsets.Natives;
    using GameOffsets.Objects.UiElement;
    using ImGuiNET;
    using Newtonsoft.Json;
    using GameHelper.Utils;

    public sealed class WSCrafterCore : PCore<WSCrafterSettings>
    {
        private const int InventoryColumns = 12;
        private const int InventoryRows = 5;
        private const int InventorySlots = InventoryColumns * InventoryRows;
        private const int KnownItemPointerOffset = 0x4E0;
        private const long IdleScanIntervalMs = 250;
        private const int ResultPollMs = 32;
        private const int CursorSettleMs = 20;
        private const long CurrencyScanIntervalMs = 3000;

        private object? handleObj;
        private readonly Dictionary<Type, MethodInfo> readStdVectorMethods = new();

        private readonly List<CraftingSlot> latestCraftingSlots = new();
        private readonly Dictionary<CurrencyKind, SlotInfo> latestCurrencies = new();
        private readonly List<CurrencyDebugInfo> latestCurrencyCandidates = new();
        private string latestStatus = "Waiting for stash/inventory UI.";
        private IntPtr latestGameUiAddress = IntPtr.Zero;
        private IntPtr latestLeftPanelAddress = IntPtr.Zero;
        private IntPtr latestRightPanelAddress = IntPtr.Zero;
        private bool latestLeftPanelVisible;
        private bool latestRightPanelVisible;
        private int latestLeftPanelItemsScanned;
        private int latestRightPanelItemsScanned;
        private IntPtr latestInventoryGridRoot = IntPtr.Zero;
        private bool automationActive;
        private AutomationPhase automationPhase = AutomationPhase.Idle;
        private long nextAutomationActionAt;
        private long runStartedAt;
        private bool planLocked;
        private IntPtr gameWindow;
        private Size scannedClientSize;
        private Rectangle craftingClient;
        private readonly Queue<string> recentEvents = new();
        private readonly List<string> logBatch = new();
        private int inventoryScanCount;
        private int currencyScanCount;
        private int resultChecks;
        private CurrencyKind? activeCurrencyPhaseKind;
        private bool activeCurrencyHeld;
        private CurrencyKind pendingCurrencyKind;
        private Vector2 pendingCurrencyCenter;
        private Vector2 pendingWaystoneCenter;
        private int pendingWaystoneSlotIndex = -1;
        private int pendingWaystoneColumn = -1;
        private int pendingWaystoneRow = -1;
        private Rarity pendingWaystoneRarity;
        private int pendingWaystoneExplicitMods;
        private long currencySelectedAt;
        private long appliedAt;
        private long pendingItemUpdateDeadline;
        private int automationActionsSent;
        private string automationStatus = "Idle.";
        private readonly HashSet<int> vaalAttemptedSlotIndexes = new();
        private string latestMemoryScanStatus = "No memory scan yet.";
        private long nextVisibleTargetsUpdateTick;
        private long nextCurrencyScanTick;
        private IntPtr cachedCurrencyLeftPanelAddress = IntPtr.Zero;
        private IntPtr cachedCurrencyRightPanelAddress = IntPtr.Zero;
        private long currencyScanStartedAt;
        private bool forceCurrencyRescan = true;
        private IEnumerator<(SlotInfo? Slot, bool Left)>? currencyScan;
        private readonly List<SlotInfo> scanningLeftSlots = new();
        private readonly List<SlotInfo> scanningRightSlots = new();
        private bool cachedCurrencyLeftVisible;
        private bool cachedCurrencyRightVisible;
        private IEnumerator<SlotInfo?>? inventoryScan;
        private readonly List<SlotInfo> scanningInventorySlots = new();
        private readonly List<SlotInfo> cachedInventorySlots = new();
        private IntPtr cachedInventoryGridRoot = IntPtr.Zero;
        private long nextInventoryScanTick;
        private long inventoryScanStartedAt;
        private int currencyElementsVisited;
        private int currencyPointersValidated;
        private int currencyRectFailures;

        private string SettingPathname => Path.Join(this.DllDirectory, "config", "settings.txt");

        public override void OnEnable(bool isGameOpened)
        {
            if (File.Exists(this.SettingPathname))
            {
                try
                {
                    this.Settings = JsonConvert.DeserializeObject<WSCrafterSettings>(File.ReadAllText(this.SettingPathname)) ?? new WSCrafterSettings();
                }
                catch (Exception ex)
                {
                    Console.WriteLine($"[WSCrafter] Failed to load settings: {ex.Message}");
                    this.Settings = new WSCrafterSettings();
                }
            }

            this.NormalizeSettings();
            this.InitReflection();
        }

        public override void OnDisable()
        {
            this.handleObj = null;
            this.readStdVectorMethods.Clear();
            this.ResetScanState();
            this.StopAutomation("Disabled.");
        }

        public override void SaveSettings()
        {
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(this.SettingPathname) ?? string.Empty);
                File.WriteAllText(this.SettingPathname, JsonConvert.SerializeObject(this.Settings, Formatting.Indented));
            }
            catch (Exception ex)
            {
                Console.WriteLine($"[WSCrafter] Failed to save settings: {ex.Message}");
            }
        }

        public override void DrawSettings()
        {
            this.NormalizeSettings();

            var changed = false;
            changed |= ImGui.Checkbox("Enable overlay", ref this.Settings.EnableOverlay);
            changed |= ImGui.Checkbox("Highlight inventory waystones", ref this.Settings.ShowInventoryHighlights);
            changed |= ImGui.Checkbox("Highlight located currency", ref this.Settings.ShowCurrencyHighlights);
            changed |= ImGui.Checkbox("Show debug info", ref this.Settings.ShowDebugInfo);

            ImGui.SeparatorText("Crafting Plan");
            changed |= ImGui.Checkbox("Alchemy maps below rare", ref this.Settings.ApplyAlchemyToNormalMaps);
            changed |= ImGui.Checkbox("Exalt rare maps to target mod count", ref this.Settings.ApplyExaltedToRareMaps);
            changed |= ImGui.Checkbox("Vaal as final step", ref this.Settings.ApplyVaalAsFinalStep);
            changed |= ImGui.SliderInt("Target explicit mods", ref this.Settings.TargetExplicitMods, 1, 6);

            ImGui.SeparatorText("Automation");
            changed |= ImGui.SliderFloat("Start delay (sec)", ref this.Settings.AutomationStartDelaySeconds, 0.5f, 5f, "%.1f");
            changed |= ImGui.SliderInt("Click delay (ms)", ref this.Settings.AutomationClickDelayMs, 50, 500);
            changed |= ImGui.SliderInt("Step delay (ms)", ref this.Settings.AutomationStepDelayMs, 150, 1500);
            changed |= ImGui.SliderInt("Item update timeout (ms)", ref this.Settings.AutomationItemUpdateTimeoutMs, 500, 5000);
            changed |= ImGuiHelper.NonContinuousEnumComboBox("Emergency stop key", ref this.Settings.AutomationAbortKey);
            if (!this.automationActive && !this.Settings.EnableOverlay)
            {
                ImGui.TextWrapped("Turn on Enable overlay before starting a craft.");
            }
            else if (!this.automationActive)
            {
                if (ImGui.Button("Start crafting selected waystones"))
                {
                    this.StartAutomation();
                }
            }
            else if (ImGui.Button("Stop crafting"))
            {
                this.StopAutomation("Stopped by user.");
            }

            ImGui.SameLine();
            if (ImGui.Button("Kill automation now"))
            {
                this.StopAutomation("Killed by user.");
            }

            ImGui.TextWrapped($"Automation: {this.automationStatus}");

            if (ImGui.CollapsingHeader("Recent crafting events"))
            {
                ImGui.TextUnformatted("Full history in logs/plugins.log under [WSCrafter]");
                foreach (var line in this.recentEvents)
                {
                    ImGui.TextUnformatted(line);
                }
            }

            ImGui.SeparatorText("Inventory Slots");
            changed |= this.DrawSelectionControls();
            changed |= this.DrawSelectionGrid(interactive: true);

            ImGui.SeparatorText("Colors");
            changed |= ImGui.ColorEdit4("Missing currency", ref this.Settings.MissingMapColor);
            changed |= ImGui.ColorEdit4("Pending craft", ref this.Settings.PendingCraftColor);
            changed |= ImGui.ColorEdit4("Ready map", ref this.Settings.ReadyMapColor);
            changed |= ImGui.ColorEdit4("Currency", ref this.Settings.CurrencyColor);
            changed |= ImGui.SliderFloat("Border thickness", ref this.Settings.BorderThickness, 1f, 8f, "%.1f");

            if (changed)
            {
                this.SaveSettings();
            }
        }

        public override void DrawUI()
        {
            if (!this.Settings.EnableOverlay)
            {
                if (this.automationActive)
                {
                    this.StopAutomation("Stopped: overlay disabled.");
                }
                this.ResetScanState();
                return;
            }

            if (this.automationActive && NativeMouse.IsKeyDown((int)this.Settings.AutomationAbortKey))
            {
                this.StopAutomation($"Emergency stopped by {this.Settings.AutomationAbortKey}.");
            }

            if (Core.States.GameCurrentState != GameStateTypes.InGameState)
            {
                if (this.automationActive)
                {
                    this.StopAutomation("Stopped: game is no longer in-game.");
                }
                this.ResetScanState();
                return;
            }

            if ((this.handleObj is not SafeHandle handle || handle.IsClosed || handle.IsInvalid) && !this.InitReflection())
            {
                if (this.automationActive)
                {
                    this.StopAutomation("Stopped: game process is unavailable.");
                }
                this.ResetScanState();
                return;
            }

            try
            {
                if (!this.planLocked && this.ShouldUpdateVisibleTargets())
                {
                    this.UpdateVisibleTargets();
                }

                this.UpdateAutomation();
            }
            catch (Exception ex) when (this.automationActive)
            {
                this.StopAutomation($"Stopped during {this.automationPhase}: {ex.Message}");
                this.ResetScanState();
                this.Logger.Error("Crafting failed.", ex);
                return;
            }

            this.DrawOverlayHighlights();
            this.DrawAutomationStatusOverlay();

            if (this.Settings.ShowDebugInfo)
            {
                this.DrawDebugWindow();
            }
        }

        private bool ShouldUpdateVisibleTargets()
        {
            var now = Environment.TickCount64;
            if (this.currencyScan == null && this.inventoryScan == null && now < this.nextVisibleTargetsUpdateTick)
            {
                return false;
            }

            this.nextVisibleTargetsUpdateTick = now + IdleScanIntervalMs;
            return true;
        }

        private void UpdateVisibleTargets()
        {
            // Slot rectangles use GameHelper's client size. A resize invalidates
            // both the completed snapshots and any partially scanned rectangles.
            var size = Core.Process.WindowArea.Size;
            if (this.scannedClientSize != size)
            {
                this.ResetScanState();
                this.scannedClientSize = size;
            }

            this.latestStatus = "Open your currency stash tab and inventory.";
            this.latestGameUiAddress = IntPtr.Zero;
            this.latestLeftPanelAddress = IntPtr.Zero;
            this.latestRightPanelAddress = IntPtr.Zero;
            this.latestLeftPanelVisible = false;
            this.latestRightPanelVisible = false;
            this.latestInventoryGridRoot = IntPtr.Zero;

            var gameUi = Core.States.InGameStateObject.GameUi;
            if (gameUi == null || gameUi.Address == IntPtr.Zero)
            {
                this.ResetScanState();
                return;
            }

            this.latestGameUiAddress = gameUi.Address;
            this.latestLeftPanelAddress = gameUi.LeftPanel.Address;
            this.latestRightPanelAddress = gameUi.RightPanel.Address;
            this.latestLeftPanelVisible = gameUi.LeftPanel.Address != IntPtr.Zero && this.IsElementVisible(gameUi.LeftPanel.Address);
            this.latestRightPanelVisible = gameUi.RightPanel.Address != IntPtr.Zero && this.IsElementVisible(gameUi.RightPanel.Address);

            // Currency tabs do not depend on the character inventory's child-index path.
            this.UpdateCurrencyTargets(gameUi);

            if (this.latestRightPanelVisible)
            {
                var inventoryRoot = this.ResolveInventoryGridRoot(gameUi.RightPanel.Address);
                this.latestInventoryGridRoot = inventoryRoot;
                if (inventoryRoot != IntPtr.Zero)
                {
                    this.UpdateInventoryTargets(inventoryRoot);
                    this.latestCraftingSlots.Clear();

                    foreach (var slot in this.cachedInventorySlots)
                    {
                        if (slot.Index < 0 || slot.Index >= InventorySlots || !this.Settings.SelectedInventorySlots[slot.Index])
                        {
                            continue;
                        }

                        if (IsWaystoneLike(slot.Item))
                        {
                            this.latestCraftingSlots.Add(this.BuildCraftingSlot(slot));
                        }
                    }

                    this.latestStatus = $"Inventory grid found. Selected waystones: {this.latestCraftingSlots.Count}.";
                    return;
                }
            }

            this.inventoryScan?.Dispose();
            this.inventoryScan = null;
            this.cachedInventoryGridRoot = IntPtr.Zero;
            this.cachedInventorySlots.Clear();
            this.latestCraftingSlots.Clear();
            this.latestStatus = "Inventory grid unavailable. Currency scanning continues independently.";
        }

        private void ResetScanState()
        {
            this.currencyScan?.Dispose();
            this.currencyScan = null;
            this.inventoryScan?.Dispose();
            this.inventoryScan = null;
            this.cachedInventoryGridRoot = IntPtr.Zero;
            this.cachedInventorySlots.Clear();
            this.latestCraftingSlots.Clear();
            this.latestCurrencies.Clear();
            this.latestCurrencyCandidates.Clear();
            this.latestInventoryGridRoot = IntPtr.Zero;
            this.scanningInventorySlots.Clear();
            this.scanningLeftSlots.Clear();
            this.scanningRightSlots.Clear();
            this.latestLeftPanelItemsScanned = 0;
            this.latestRightPanelItemsScanned = 0;
            this.forceCurrencyRescan = true;
        }

        private void UpdateInventoryTargets(IntPtr gridRoot)
        {
            var now = Environment.TickCount64;
            if (this.cachedInventoryGridRoot != gridRoot)
            {
                this.inventoryScan?.Dispose();
                this.inventoryScan = null;
                this.cachedInventorySlots.Clear();
                this.cachedInventoryGridRoot = gridRoot;
                this.nextInventoryScanTick = 0;
            }

            if (this.inventoryScan == null && now >= this.nextInventoryScanTick)
            {
                this.scanningInventorySlots.Clear();
                this.inventoryScan = this.ScanDirectChildItemSlots(gridRoot).GetEnumerator();
                this.inventoryScanStartedAt = now;
                this.inventoryScanCount++;
            }

            if (this.inventoryScan == null)
            {
                return;
            }

            var complete = AdvanceScan(this.inventoryScan, 4, slot =>
            {
                if (slot != null)
                {
                    this.scanningInventorySlots.Add(slot);
                }
            });

            if (!complete)
            {
                return;
            }

            this.inventoryScan.Dispose();
            this.inventoryScan = null;
            this.cachedInventorySlots.Clear();
            this.cachedInventorySlots.AddRange(this.scanningInventorySlots
                .GroupBy(slot => slot.Index)
                .Select(group => group.OrderByDescending(slot => slot.Size.X * slot.Size.Y).First())
                .OrderBy(slot => slot.Column).ThenBy(slot => slot.Row));
            this.nextInventoryScanTick = this.automationActive ? long.MaxValue : Environment.TickCount64 + IdleScanIntervalMs;
            if (this.automationActive)
            {
                this.TraceRun($"Inventory snapshot in {Environment.TickCount64 - this.inventoryScanStartedAt} ms, {this.cachedInventorySlots.Count} items.");
            }
        }

        private void UpdateCurrencyTargets(ImportantUiElements gameUi)
        {
            var panelsChanged = this.cachedCurrencyLeftPanelAddress != this.latestLeftPanelAddress ||
                                this.cachedCurrencyRightPanelAddress != this.latestRightPanelAddress ||
                                this.cachedCurrencyLeftVisible != this.latestLeftPanelVisible ||
                                this.cachedCurrencyRightVisible != this.latestRightPanelVisible;
            var now = Environment.TickCount64;
            if (panelsChanged || this.forceCurrencyRescan)
            {
                this.currencyScan?.Dispose();
                this.currencyScan = null;
                this.latestCurrencies.Clear();
                this.latestCurrencyCandidates.Clear();
                this.latestLeftPanelItemsScanned = this.latestRightPanelItemsScanned = 0;
                this.nextCurrencyScanTick = 0;
                this.cachedCurrencyLeftPanelAddress = this.latestLeftPanelAddress;
                this.cachedCurrencyRightPanelAddress = this.latestRightPanelAddress;
                this.cachedCurrencyLeftVisible = this.latestLeftPanelVisible;
                this.cachedCurrencyRightVisible = this.latestRightPanelVisible;
                this.forceCurrencyRescan = false;
            }

            if (!this.latestLeftPanelVisible && !this.latestRightPanelVisible)
            {
                return;
            }

            if (this.currencyScan == null)
            {
                // A stash tab switch can leave the panel address unchanged. Checking at
                // most three known slots is cheaper than walking both UI trees again.
                foreach (var (kind, slot) in this.latestCurrencies.ToArray())
                {
                    if (!this.IsCurrentSlot(slot) && !this.RefreshCurrencySlot(kind, slot))
                    {
                        this.latestCurrencies.Remove(kind);
                        this.nextCurrencyScanTick = 0;
                    }
                }

                if (now < this.nextCurrencyScanTick || !this.NeedsCurrencyScan())
                {
                    return;
                }

                this.scanningLeftSlots.Clear();
                this.scanningRightSlots.Clear();
                this.currencyScanStartedAt = now;
                this.currencyScanCount++;
                this.currencyElementsVisited = 0;
                this.currencyPointersValidated = 0;
                this.currencyRectFailures = 0;
                this.currencyScan = this.ScanCurrencyPanels(gameUi).GetEnumerator();
            }

            if (this.currencyScan != null)
            {
                // The iterator yields between pointer probes, keeping UI traversal off any
                // one long render frame without using GameHelper objects from another thread.
                var complete = AdvanceScan(this.currencyScan, 4, entry =>
                {
                    var (slot, left) = entry;
                    if (slot != null)
                    {
                        (left ? this.scanningLeftSlots : this.scanningRightSlots).Add(slot);
                    }
                });

                if (complete)
                {
                    this.currencyScan.Dispose();
                    this.currencyScan = null;
                    this.nextCurrencyScanTick = Environment.TickCount64 + CurrencyScanIntervalMs;
                    // Swap only a finished scan into the planner. Partial scans used to
                    // turn already located currencies into "Missing" for several frames.
                    this.PublishCurrencyScan();
                    if (this.automationActive)
                    {
                        this.TraceRun($"Currency scan in {Environment.TickCount64 - this.currencyScanStartedAt} ms, {this.currencyElementsVisited} elements, found {string.Join(", ", this.latestCurrencies.Keys)}.");
                    }
                }
            }
        }

        private bool NeedsCurrencyScan()
        {
            return (this.Settings.ApplyAlchemyToNormalMaps && !this.latestCurrencies.ContainsKey(CurrencyKind.Alchemy)) ||
                   (this.Settings.ApplyExaltedToRareMaps && !this.latestCurrencies.ContainsKey(CurrencyKind.Exalted)) ||
                   (this.Settings.ApplyVaalAsFinalStep && !this.latestCurrencies.ContainsKey(CurrencyKind.Vaal));
        }

        private bool IsCurrentSlot(SlotInfo slot)
        {
            return this.TryReadMemory<IntPtr>(slot.UiElement + KnownItemPointerOffset, out var ptr) &&
                   ptr == slot.ItemPointer &&
                   PluginUiElementReflection.TryGetAbsoluteRect(slot.UiElement, out var pos, out var size) &&
                   Vector2.DistanceSquared(pos + size * 0.5f, slot.Center) <= 4;
        }

        private static bool AdvanceScan<T>(IEnumerator<T> scan, int budgetMilliseconds, Action<T> collect)
        {
            var timer = Stopwatch.StartNew();
            while (timer.ElapsedMilliseconds < budgetMilliseconds)
            {
                if (!scan.MoveNext())
                {
                    return true;
                }

                collect(scan.Current);
            }

            return false;
        }

        private IEnumerable<(SlotInfo? Slot, bool Left)> ScanCurrencyPanels(ImportantUiElements gameUi)
        {
            if (this.latestLeftPanelVisible)
            {
                foreach (var slot in this.ScanItemSlots(gameUi.LeftPanel.Address))
                {
                    yield return (slot, true);
                }
            }
            if (this.latestRightPanelVisible)
            {
                foreach (var slot in this.ScanItemSlots(gameUi.RightPanel.Address))
                {
                    yield return (slot, false);
                }
            }
        }

        private void PublishCurrencyScan()
        {
            this.latestCurrencies.Clear();
            this.latestCurrencyCandidates.Clear();
            var left = this.scanningLeftSlots.GroupBy(x => x.ItemPointer).Select(x => x.OrderByDescending(slot => slot.Size.X * slot.Size.Y).First()).ToList();
            var right = this.scanningRightSlots.GroupBy(x => x.ItemPointer).Select(x => x.OrderByDescending(slot => slot.Size.X * slot.Size.Y).First()).ToList();
            this.latestLeftPanelItemsScanned = left.Count;
            this.latestRightPanelItemsScanned = right.Count;
            foreach (var slot in left.Concat(right))
            {
                this.TrackCurrency(slot);
            }
            this.scanningLeftSlots.Clear();
            this.scanningRightSlots.Clear();
        }

        private IntPtr ResolveInventoryGridRoot(IntPtr rightPanel)
        {
            var inventoryPanel = this.ResolvePath(rightPanel, new[] { 5 });
            if (inventoryPanel != IntPtr.Zero && this.IsElementVisible(inventoryPanel))
            {
                var grid = this.ResolvePath(inventoryPanel, new[] { 39 });
                if (grid != IntPtr.Zero)
                {
                    return grid;
                }
            }

            var coopInventoryPanel = this.ResolvePath(rightPanel, new[] { 3, 0, 0, 1 });
            if (coopInventoryPanel != IntPtr.Zero && this.IsElementVisible(coopInventoryPanel))
            {
                var grid = this.ResolvePath(coopInventoryPanel, new[] { 0, 2 });
                if (grid != IntPtr.Zero)
                {
                    return grid;
                }
            }

            return IntPtr.Zero;
        }

        private void TrackCurrency(SlotInfo slot)
        {
            var name = GetItemNameOrFallback(slot.Item);
            if (TryGetCurrencyKind(slot.Item, out var kind))
            {
                this.latestCurrencyCandidates.Add(new CurrencyDebugInfo(kind.ToString(), true, name, slot.Item.Path ?? string.Empty, slot));
                this.latestCurrencies.TryAdd(kind, slot);
                return;
            }

            if (LooksCurrencyLike(slot.Item, name))
            {
                this.latestCurrencyCandidates.Add(new CurrencyDebugInfo("Unmatched", false, name, slot.Item.Path ?? string.Empty, slot));
            }
        }

        private CraftingSlot BuildCraftingSlot(SlotInfo slot)
        {
            if (!TryGetItemName(slot.Item, out var name))
            {
                name = "Unknown item";
            }

            var rarity = Rarity.Normal;
            var explicitMods = 0;
            if (slot.Item.TryGetComponent<Mods>(out var mods))
            {
                rarity = mods.Rarity;
                explicitMods = mods.ExplicitMods.Count;
            }

            var state = CraftingState.Ready;
            var nextStep = "Ready";
            CurrencyKind? neededCurrency = null;

            if (this.IsCraftingComplete(slot))
            {
                nextStep = "Already corrupted";
            }
            else if (slot.Index >= 0 && this.vaalAttemptedSlotIndexes.Contains(slot.Index))
            {
                nextStep = "Vaal attempted";
            }
            else if (this.Settings.ApplyAlchemyToNormalMaps && IsBelowRare(rarity))
            {
                neededCurrency = CurrencyKind.Alchemy;
                state = this.latestCurrencies.ContainsKey(CurrencyKind.Alchemy) ? CraftingState.NeedsAlchemy : CraftingState.MissingCurrency;
                nextStep = this.latestCurrencies.ContainsKey(CurrencyKind.Alchemy) ? "Use Orb of Alchemy" : "Missing Orb of Alchemy";
            }
            else if (this.Settings.ApplyExaltedToRareMaps && rarity == Rarity.Rare && explicitMods < this.Settings.TargetExplicitMods)
            {
                neededCurrency = CurrencyKind.Exalted;
                state = this.latestCurrencies.ContainsKey(CurrencyKind.Exalted) ? CraftingState.NeedsExalted : CraftingState.MissingCurrency;
                nextStep = this.latestCurrencies.ContainsKey(CurrencyKind.Exalted)
                    ? $"Use Exalted Orb ({explicitMods}/{this.Settings.TargetExplicitMods} explicit)"
                    : "Missing Exalted Orb";
            }
            else if (this.Settings.ApplyVaalAsFinalStep)
            {
                neededCurrency = CurrencyKind.Vaal;
                state = this.latestCurrencies.ContainsKey(CurrencyKind.Vaal) ? CraftingState.NeedsVaal : CraftingState.MissingCurrency;
                nextStep = this.latestCurrencies.ContainsKey(CurrencyKind.Vaal) ? "Use Vaal Orb" : "Missing Vaal Orb";
            }

            if (state == CraftingState.MissingCurrency && this.currencyScan != null)
            {
                state = CraftingState.Scanning;
                nextStep = "Checking currency";
            }

            return new CraftingSlot(slot, name, rarity, explicitMods, state, nextStep, neededCurrency);
        }

        private void StartAutomation()
        {
            this.automationActive = true;
            this.automationPhase = AutomationPhase.PrepareStep;
            this.automationActionsSent = 0;
            this.activeCurrencyPhaseKind = null;
            this.activeCurrencyHeld = false;
            this.vaalAttemptedSlotIndexes.Clear();
            this.runStartedAt = Environment.TickCount64;
            this.recentEvents.Clear();
            this.currencyScanCount = this.currencyScan == null ? 0 : 1;
            this.inventoryScanCount = 0;
            this.inventoryScan?.Dispose();
            this.inventoryScan = null;
            this.nextInventoryScanTick = this.nextCurrencyScanTick = this.nextVisibleTargetsUpdateTick = 0;
            this.nextAutomationActionAt = this.runStartedAt + (long)(this.Settings.AutomationStartDelaySeconds * 1000);
            this.TraceRun($"Start. Delay {this.Settings.AutomationStartDelaySeconds:0.0}s, click {this.Settings.AutomationClickDelayMs} ms, step {this.Settings.AutomationStepDelayMs} ms, timeout {this.Settings.AutomationItemUpdateTimeoutMs} ms.");
            this.FlushLog();
            this.HideSettingsWindow();
            this.gameWindow = this.TryGetGameWindowHandle();
            NativeMouse.FocusWindow(this.gameWindow);
            this.automationStatus = $"Starting in {this.Settings.AutomationStartDelaySeconds:0.0}s. Focus the game window. Emergency stop: {this.Settings.AutomationAbortKey}.";
        }

        private void TraceRun(string message)
        {
            var line = $"+{Environment.TickCount64 - this.runStartedAt} ms  {message}";
            this.recentEvents.Enqueue(line);
            if (this.recentEvents.Count > 12)
            {
                this.recentEvents.Dequeue();
            }

            // GameHelper's Logger writes synchronously. Batch events so that
            // polling and ordinary frames never need a disk write.
            this.logBatch.Add(line);
            if (this.logBatch.Count >= 12)
            {
                this.FlushLog();
            }
        }

        private void FlushLog()
        {
            if (this.logBatch.Count > 0)
            {
                this.Logger.Info(string.Join(Environment.NewLine + "[WSCrafter] ", this.logBatch));
                this.logBatch.Clear();
            }
        }

        private void StopAutomation(string reason)
        {
            NativeMouse.SetShiftState(false);
            if (this.automationActive)
            {
                this.TraceRun($"{reason} Inventory scans {this.inventoryScanCount}, currency scans {this.currencyScanCount}.");
                this.FlushLog();
            }

            this.automationActive = false;
            this.planLocked = false;
            this.automationPhase = AutomationPhase.Idle;
            this.activeCurrencyPhaseKind = null;
            this.activeCurrencyHeld = false;
            this.nextAutomationActionAt = 0;
            this.nextInventoryScanTick = this.nextVisibleTargetsUpdateTick = 0;
            this.automationStatus = reason;
        }

        private void UpdateAutomation()
        {
            if (!this.automationActive)
            {
                return;
            }

            if (this.planLocked && (!Core.Process.Foreground || Core.IsSettingsMenuOpen))
            {
                this.StopAutomation("Stopped: game lost focus or settings opened.");
                return;
            }

            var now = Environment.TickCount64;
            if (now < this.nextAutomationActionAt)
            {
                if (!this.planLocked)
                {
                    this.automationStatus = $"Starting in {(this.nextAutomationActionAt - now) / 1000.0:0.0}s. Emergency stop: {this.Settings.AutomationAbortKey}.";
                }

                return;
            }

            if (!this.CanRunAutomation(out var blockedReason))
            {
                this.StopAutomation(blockedReason);
                return;
            }

            if (!this.planLocked)
            {
                if (this.inventoryScan != null || this.currencyScan != null)
                {
                    this.automationStatus = "Finishing initial scan.";
                    return;
                }

                this.planLocked = true;
                this.TraceRun($"Ready. {this.latestCraftingSlots.Count} waystones, currencies {string.Join(", ", this.latestCurrencies.Keys)}. Client origin ({this.craftingClient.X},{this.craftingClient.Y}), size {this.craftingClient.Width}x{this.craftingClient.Height}.");
            }

            if (this.automationPhase == AutomationPhase.WaitForItemUpdate)
            {
                if (!this.CheckResult(now))
                {
                    return;
                }

                // The configured step delay has already elapsed. Prepare the next
                // target this frame, including a change of currency if necessary.
                this.automationPhase = AutomationPhase.PrepareStep;
            }

            if (this.automationPhase == AutomationPhase.PrepareStep)
            {
                if (!this.TryPrepareNextCraftAction(out var prepareReason))
                {
                    this.StopAutomation(prepareReason);
                    return;
                }

                this.automationPhase = this.activeCurrencyHeld ? AutomationPhase.LeftClickWaystone : AutomationPhase.RightClickCurrency;
                this.MoveForClick(this.activeCurrencyHeld ? this.pendingWaystoneCenter : this.pendingCurrencyCenter, CursorSettleMs);
                return;
            }

            if (this.automationPhase == AutomationPhase.MoveToWaystone)
            {
                this.automationPhase = AutomationPhase.LeftClickWaystone;
                var remaining = (int)Math.Max(0, this.currencySelectedAt + this.Settings.AutomationClickDelayMs - now);
                this.MoveForClick(this.pendingWaystoneCenter, Math.Max(CursorSettleMs, remaining));
                return;
            }

            if (!this.CheckCurrency())
            {
                this.StopAutomation($"Stopped: {this.pendingCurrencyKind} stack changed or disappeared.");
                return;
            }

            if (this.automationPhase == AutomationPhase.RightClickCurrency)
            {
                if (!NativeMouse.TryClick(this.gameWindow, this.craftingClient, this.pendingCurrencyCenter, right: true))
                {
                    this.StopAutomation("Stopped: cursor moved off currency.");
                    return;
                }

                NativeMouse.SetShiftState(true);
                this.activeCurrencyHeld = true;
                this.TraceRun($"Selected {this.pendingCurrencyKind}.");
                this.currencySelectedAt = Environment.TickCount64;
                this.automationPhase = AutomationPhase.MoveToWaystone;
                this.nextAutomationActionAt = this.currencySelectedAt + CursorSettleMs;
                return;
            }

            var target = this.latestCraftingSlots.First(x => x.Slot.Index == this.pendingWaystoneSlotIndex);
            var current = this.ReadTarget(target.Slot, allowReplacement: false);
            if (current == null || current.NeededCurrency != this.pendingCurrencyKind ||
                current.Rarity != this.pendingWaystoneRarity || current.ExplicitMods != this.pendingWaystoneExplicitMods ||
                !this.Settings.SelectedInventorySlots[this.pendingWaystoneSlotIndex])
            {
                this.StopAutomation($"Stopped: waystone changed at {this.pendingWaystoneColumn},{this.pendingWaystoneRow}.");
                return;
            }

            if (!NativeMouse.TryClick(this.gameWindow, this.craftingClient, this.pendingWaystoneCenter, right: false))
            {
                this.StopAutomation("Stopped: cursor moved off waystone.");
                return;
            }

            this.automationActionsSent++;
            this.appliedAt = Environment.TickCount64;
            this.pendingItemUpdateDeadline = this.appliedAt + this.Settings.AutomationItemUpdateTimeoutMs;
            this.nextAutomationActionAt = this.appliedAt + this.Settings.AutomationStepDelayMs;
            this.automationPhase = AutomationPhase.WaitForItemUpdate;
            this.resultChecks = 0;
            this.automationStatus = $"Waiting for {this.pendingCurrencyKind} on {this.pendingWaystoneColumn},{this.pendingWaystoneRow}.";
            this.TraceRun($"Click {this.pendingCurrencyKind} at {this.pendingWaystoneColumn},{this.pendingWaystoneRow} ({current.Rarity}, {current.ExplicitMods} mods).");
        }

        private void MoveForClick(Vector2 center, int delayMs)
        {
            if (!NativeMouse.Move(this.gameWindow, this.craftingClient, center))
            {
                this.StopAutomation("Stopped: failed to position cursor.");
                return;
            }

            this.nextAutomationActionAt = Environment.TickCount64 + delayMs;
        }

        private bool CheckResult(long now)
        {
            var index = this.latestCraftingSlots.FindIndex(x => x.Slot.Index == this.pendingWaystoneSlotIndex);
            var current = this.ReadTarget(this.latestCraftingSlots[index].Slot, allowReplacement: true);
            this.resultChecks++;
            if (current != null && this.IsPendingItemUpdateObserved(current))
            {
                this.latestCraftingSlots[index] = current;
                this.TraceRun($"Confirmed {this.pendingCurrencyKind} after {now - this.appliedAt} ms (checks: {this.resultChecks}, {current.Rarity}, {current.ExplicitMods} mods).");
                return true;
            }

            if (now >= this.pendingItemUpdateDeadline)
            {
                var reason = $"No {this.pendingCurrencyKind} confirmation at {this.pendingWaystoneColumn},{this.pendingWaystoneRow} after {now - this.appliedAt} ms (checks: {this.resultChecks}).";
                if (this.pendingCurrencyKind == CurrencyKind.Vaal)
                {
                    this.vaalAttemptedSlotIndexes.Add(this.pendingWaystoneSlotIndex);
                    this.latestCraftingSlots.RemoveAt(index);
                    this.TraceRun(reason + " Skipping slot.");
                    return true;
                }

                this.StopAutomation("Stopped: " + reason);
                return false;
            }

            this.nextAutomationActionAt = Math.Min(now + ResultPollMs, this.pendingItemUpdateDeadline);
            return false;
        }

        private bool CanRunAutomation(out string reason)
        {
            if (Core.States.GameCurrentState != GameStateTypes.InGameState)
            {
                reason = "Stopped: game is not in-game.";
                return false;
            }

            if (!Core.Process.Foreground)
            {
                reason = "Stopped: focus the Path of Exile window.";
                return false;
            }

            if (!NativeMouse.TryGetClientArea(this.gameWindow, out var client) ||
                client.Size != this.scannedClientSize || client.Size != Core.Process.WindowArea.Size ||
                (this.planLocked && client != this.craftingClient))
            {
                reason = "Stopped: game window moved, resized or unavailable. Restart after the overlay aligns.";
                return false;
            }

            this.craftingClient = client;
            var gameUi = Core.States.InGameStateObject.GameUi;
            if (gameUi == null || gameUi.Address == IntPtr.Zero)
            {
                reason = "Stopped: game UI is not ready.";
                return false;
            }

            if (gameUi.ChatParent.IsChatActive)
            {
                reason = "Stopped: chat is active.";
                return false;
            }

            if (Core.IsSettingsMenuOpen || this.latestInventoryGridRoot == IntPtr.Zero ||
                gameUi.Address != this.latestGameUiAddress || gameUi.RightPanel.Address != this.latestRightPanelAddress ||
                !this.IsElementVisible(this.latestRightPanelAddress) ||
                this.ResolveInventoryGridRoot(this.latestRightPanelAddress) != this.latestInventoryGridRoot ||
                (this.latestLeftPanelVisible && (gameUi.LeftPanel.Address != this.latestLeftPanelAddress ||
                                                !this.IsElementVisible(this.latestLeftPanelAddress))))
            {
                reason = "Stopped: settings open or inventory/stash changed.";
                return false;
            }

            reason = string.Empty;
            return true;
        }

        private void HideSettingsWindow()
        {
            try
            {
                var settingsType = typeof(Core).Assembly.GetType("GameHelper.Settings.SettingsWindow");
                var visibleField = settingsType?.GetField("isSettingsWindowVisible", BindingFlags.Static | BindingFlags.NonPublic);
                visibleField?.SetValue(null, false);

                var menuOpenProperty = typeof(Core).GetProperty(nameof(Core.IsSettingsMenuOpen), BindingFlags.Static | BindingFlags.Public);
                menuOpenProperty?.SetValue(null, false);
            }
            catch (Exception ex)
            {
                Console.WriteLine($"[WSCrafter] Failed to hide settings window: {ex.Message}");
            }
        }

        private IntPtr TryGetGameWindowHandle()
        {
            try
            {
                var infoProperty = Core.Process.GetType().GetProperty("Information", BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public);
                if (infoProperty?.GetValue(Core.Process) is System.Diagnostics.Process process)
                {
                    return process.MainWindowHandle;
                }
            }
            catch
            {
            }

            return IntPtr.Zero;
        }

        private bool TryPrepareNextCraftAction(out string reason)
        {
            // Phase-based selection: process all Alchemy targets first, then all Exalted targets, then all Vaal targets.
            CraftingSlot? target = null;
            CurrencyKind activeKind = CurrencyKind.Alchemy;

            var phases = new[] { CurrencyKind.Alchemy, CurrencyKind.Exalted, CurrencyKind.Vaal };
            foreach (var phaseKind in phases)
            {
                var candidate = this.latestCraftingSlots
                    .Where(slot => slot.NeededCurrency == phaseKind)
                    .OrderBy(slot => slot.Slot.Column)
                    .ThenBy(slot => slot.Slot.Row)
                    .FirstOrDefault();

                if (candidate != null)
                {
                    target = candidate;
                    activeKind = phaseKind;
                    break;
                }
            }

            if (target == null)
            {
                NativeMouse.SetShiftState(false);
                this.activeCurrencyHeld = false;
                reason = $"Complete. Sent {this.automationActionsSent} craft action(s).";
                return false;
            }

            if (this.activeCurrencyPhaseKind != activeKind)
            {
                NativeMouse.SetShiftState(false);
                this.activeCurrencyHeld = false;
                this.activeCurrencyPhaseKind = activeKind;
            }

            var currencyKind = target.NeededCurrency!.Value;
            if (!this.latestCurrencies.TryGetValue(currencyKind, out var currencySlot))
            {
                NativeMouse.SetShiftState(false);
                this.activeCurrencyHeld = false;
                reason = $"Stopped: {currencyKind} is not visible.";
                return false;
            }

            if (target.State == CraftingState.MissingCurrency)
            {
                NativeMouse.SetShiftState(false);
                this.activeCurrencyHeld = false;
                reason = $"Stopped: {target.NextStep}.";
                return false;
            }

            this.pendingCurrencyKind = currencyKind;
            this.pendingCurrencyCenter = currencySlot.Center;
            this.pendingWaystoneCenter = target.Slot.Center;
            this.pendingWaystoneSlotIndex = target.Slot.Index;
            this.pendingWaystoneColumn = target.Slot.Column;
            this.pendingWaystoneRow = target.Slot.Row;
            this.pendingWaystoneRarity = target.Rarity;
            this.pendingWaystoneExplicitMods = target.ExplicitMods;
            this.automationStatus = $"{target.NextStep} on slot {target.Slot.Column},{target.Slot.Row}.";
            reason = string.Empty;
            return true;
        }

        private bool IsPendingItemUpdateObserved(CraftingSlot current)
        {
            return this.pendingCurrencyKind switch
            {
                CurrencyKind.Alchemy => current.Rarity == Rarity.Rare,
                CurrencyKind.Exalted => current.ExplicitMods > this.pendingWaystoneExplicitMods ||
                                        current.ExplicitMods >= this.Settings.TargetExplicitMods,
                CurrencyKind.Vaal => this.IsCorrupted(current.Slot.Item),
                _ => true,
            };
        }

        private void DrawDebugWindow()
        {
            ImGui.SetNextWindowSize(new Vector2(660f, 520f), ImGuiCond.FirstUseEver);
            ImGui.Begin("WSCrafter Debugger");

            ImGui.Text($"Game State: {Core.States.GameCurrentState}");
            ImGui.Text($"Game client on desktop: {Core.Process.WindowArea}");
            ImGui.Text($"Handle ready: {this.handleObj != null}");
            ImGui.Text($"GameUi: 0x{this.latestGameUiAddress.ToInt64():X}");
            ImGui.Text($"LeftPanel: 0x{this.latestLeftPanelAddress.ToInt64():X} | Visible: {this.latestLeftPanelVisible} | Items scanned: {this.latestLeftPanelItemsScanned}");
            ImGui.Text($"RightPanel: 0x{this.latestRightPanelAddress.ToInt64():X} | Visible: {this.latestRightPanelVisible} | Items scanned: {this.latestRightPanelItemsScanned}");
            ImGui.Text($"InventoryGridRoot: 0x{this.latestInventoryGridRoot.ToInt64():X}");
            ImGui.Text($"Planner status: {this.latestStatus}");
            ImGui.Text($"Scan mode: {(this.planLocked ? "target only" : "discovery")} | Phase: {this.automationPhase}");
            ImGui.Text($"Currency scan: {(this.currencyScan != null ? "in progress" : "complete")} | UI elements visited: {this.currencyElementsVisited}");
            ImGui.Text($"Valid item pointers: {this.currencyPointersValidated} | Rectangle failures: {this.currencyRectFailures}");

            ImGui.SeparatorText("Target Currency Detection");
            this.DrawDebugCurrencyTarget(CurrencyKind.Alchemy, "Orb of Alchemy");
            this.DrawDebugCurrencyTarget(CurrencyKind.Exalted, "Exalted Orb");
            this.DrawDebugCurrencyTarget(CurrencyKind.Vaal, "Vaal Orb");

            ImGui.SeparatorText($"Selected Waystones ({this.latestCraftingSlots.Count})");
            this.DrawDebugWaystoneTable();

            ImGui.SeparatorText("Waystone Memory Scanner");
            ImGui.TextWrapped("Dump the currently visible selected waystones. Put a corrupted and clean waystone in selected slots, then compare their blocks in the output file.");
            if (ImGui.Button("Dump visible waystone memory scan"))
            {
                this.DumpVisibleWaystoneMemoryScan();
            }

            ImGui.TextWrapped(this.latestMemoryScanStatus);

            ImGui.SeparatorText($"Currency Candidates ({this.latestCurrencyCandidates.Count})");
            if (this.latestCurrencyCandidates.Count == 0)
            {
                ImGui.TextWrapped("No target or currency-like items were detected in the visible left/right panels. Open the currency tab and make sure the stash/inventory panels are visible.");
                ImGui.End();
                return;
            }

            if (ImGui.BeginTable("WSCrafterCurrencyDebugTable", 7, ImGuiTableFlags.Borders | ImGuiTableFlags.RowBg | ImGuiTableFlags.Resizable | ImGuiTableFlags.ScrollY, new Vector2(0f, 260f)))
            {
                ImGui.TableSetupColumn("Kind");
                ImGui.TableSetupColumn("Match");
                ImGui.TableSetupColumn("Name");
                ImGui.TableSetupColumn("Path");
                ImGui.TableSetupColumn("Ptr");
                ImGui.TableSetupColumn("Pos");
                ImGui.TableSetupColumn("Size");
                ImGui.TableHeadersRow();

                foreach (var candidate in this.latestCurrencyCandidates.Take(100))
                {
                    ImGui.TableNextRow();
                    ImGui.TableNextColumn();
                    ImGui.TextUnformatted(candidate.Kind);
                    ImGui.TableNextColumn();
                    ImGui.TextColored(candidate.IsTargetMatch ? new Vector4(0.35f, 1f, 0.35f, 1f) : new Vector4(1f, 0.75f, 0.25f, 1f), candidate.IsTargetMatch ? "yes" : "no");
                    ImGui.TableNextColumn();
                    ImGui.TextUnformatted(candidate.Name);
                    ImGui.TableNextColumn();
                    ImGui.TextUnformatted(candidate.Path);
                    ImGui.TableNextColumn();
                    ImGui.Text($"0x{candidate.Slot.ItemPointer.ToInt64():X}");
                    ImGui.TableNextColumn();
                    ImGui.Text($"{candidate.Slot.Pos.X:0},{candidate.Slot.Pos.Y:0}");
                    ImGui.TableNextColumn();
                    ImGui.Text($"{candidate.Slot.Size.X:0}x{candidate.Slot.Size.Y:0}");
                }

                ImGui.EndTable();
            }

            if (this.latestCurrencyCandidates.Count > 100)
            {
                ImGui.Text($"Showing first 100 of {this.latestCurrencyCandidates.Count} candidates.");
            }

            ImGui.End();
        }

        private void DrawDebugWaystoneTable()
        {
            if (this.latestCraftingSlots.Count == 0)
            {
                ImGui.TextWrapped("No selected waystone slots were detected in the visible inventory grid.");
                return;
            }

            if (ImGui.BeginTable("WSCrafterWaystoneDebugTable", 10, ImGuiTableFlags.Borders | ImGuiTableFlags.RowBg | ImGuiTableFlags.Resizable | ImGuiTableFlags.ScrollY, new Vector2(0f, 180f)))
            {
                ImGui.TableSetupColumn("Slot");
                ImGui.TableSetupColumn("Selected");
                ImGui.TableSetupColumn("Name");
                ImGui.TableSetupColumn("Rarity");
                ImGui.TableSetupColumn("Explicit");
                ImGui.TableSetupColumn("Corrupted");
                ImGui.TableSetupColumn("Vaal tried");
                ImGui.TableSetupColumn("Next");
                ImGui.TableSetupColumn("Ptr");
                ImGui.TableSetupColumn("Corrupt evidence");
                ImGui.TableHeadersRow();

                foreach (var slot in this.latestCraftingSlots.Take(100))
                {
                    var selected = slot.Slot.Index >= 0 &&
                                   slot.Slot.Index < this.Settings.SelectedInventorySlots.Length &&
                                   this.Settings.SelectedInventorySlots[slot.Slot.Index];

                    ImGui.TableNextRow();
                    ImGui.TableNextColumn();
                    ImGui.Text($"{slot.Slot.Column},{slot.Slot.Row} ({slot.Slot.Index})");
                    ImGui.TableNextColumn();
                    ImGui.TextColored(selected ? new Vector4(0.35f, 1f, 0.35f, 1f) : new Vector4(1f, 0.35f, 0.35f, 1f), selected ? "yes" : "no");
                    ImGui.TableNextColumn();
                    ImGui.TextUnformatted(slot.Name);
                    ImGui.TableNextColumn();
                    ImGui.TextUnformatted(slot.Rarity.ToString());
                    ImGui.TableNextColumn();
                    ImGui.Text(slot.ExplicitMods.ToString());
                    ImGui.TableNextColumn();
                    var isCorrupted = this.IsCorrupted(slot.Slot.Item);
                    ImGui.TextColored(isCorrupted ? new Vector4(0.35f, 1f, 0.35f, 1f) : new Vector4(1f, 0.75f, 0.25f, 1f), isCorrupted ? "yes" : "no");
                    ImGui.TableNextColumn();
                    ImGui.Text(slot.Slot.Index >= 0 && this.vaalAttemptedSlotIndexes.Contains(slot.Slot.Index) ? "yes" : "no");
                    ImGui.TableNextColumn();
                    ImGui.TextUnformatted(slot.NextStep);
                    ImGui.TableNextColumn();
                    ImGui.Text($"0x{slot.Slot.ItemPointer.ToInt64():X}");
                    ImGui.TableNextColumn();
                    ImGui.TextWrapped(this.GetCorruptionEvidence(slot.Slot.Item));
                }

                ImGui.EndTable();
            }
        }

        private void DumpVisibleWaystoneMemoryScan()
        {
            var slots = this.latestCraftingSlots
                .OrderBy(slot => slot.Slot.Column)
                .ThenBy(slot => slot.Slot.Row)
                .ToList();

            if (slots.Count == 0)
            {
                this.latestMemoryScanStatus = "No visible selected waystones to scan.";
                return;
            }

            try
            {
                var dir = Path.Combine(this.DllDirectory, "config");
                Directory.CreateDirectory(dir);
                var outputPath = Path.Combine(dir, "waystone_corruption_scan.txt");

                var sb = new StringBuilder();
                sb.AppendLine($"=== WSCrafter Waystone Corruption Scan ===");
                sb.AppendLine($"Time: {DateTime.Now:yyyy-MM-dd HH:mm:ss.fff}");
                sb.AppendLine($"Waystones: {slots.Count}");
                sb.AppendLine("Tip: compare a known clean waystone block against a known corrupted waystone block.");
                sb.AppendLine();
                sb.AppendLine("Known corruption stat enum values checked by WSCrafter:");
                sb.AppendLine($"  map_is_corrupted = {(int)GameStats.map_is_corrupted}");
                sb.AppendLine($"  map_is_corrupted_waystone = {(int)GameStats.map_is_corrupted_waystone}");
                sb.AppendLine($"  map_corrupted_waystone_additional_mods_positive_ = {(int)GameStats.map_corrupted_waystone_additional_mods_positive_}");
                sb.AppendLine($"  map_corrupted_waystone_world_area_is_random_map = {(int)GameStats.map_corrupted_waystone_world_area_is_random_map}");
                sb.AppendLine();

                foreach (var slot in slots)
                {
                    this.AppendWaystoneMemoryScan(sb, slot);
                }

                File.WriteAllText(outputPath, sb.ToString());
                this.latestMemoryScanStatus = $"Wrote {slots.Count} waystone scan(s) to {outputPath}";
            }
            catch (Exception ex)
            {
                this.latestMemoryScanStatus = $"Memory scan failed: {ex.Message}";
            }
        }

        private void AppendWaystoneMemoryScan(StringBuilder sb, CraftingSlot craft)
        {
            var item = craft.Slot.Item;
            sb.AppendLine("--------------------------------------------------------------------------------");
            sb.AppendLine($"Slot: column={craft.Slot.Column}, row={craft.Slot.Row}, index={craft.Slot.Index}");
            sb.AppendLine($"Entity: 0x{craft.Slot.ItemPointer.ToInt64():X}");
            sb.AppendLine($"Name: {craft.Name}");
            sb.AppendLine($"Path: {item.Path}");
            sb.AppendLine($"Planner: {craft.NextStep}");
            sb.AppendLine($"Rarity: {craft.Rarity}");
            sb.AppendLine($"ExplicitMods: {craft.ExplicitMods}");
            sb.AppendLine($"WSCrafter IsCorrupted: {this.IsCorrupted(item)}");
            sb.AppendLine($"Corruption evidence: {this.GetCorruptionEvidence(item)}");
            sb.AppendLine();

            if (item.TryGetComponent<Base>(out var baseComp, false))
            {
                sb.AppendLine("[Base]");
                sb.AppendLine($"  BaseItemName: {baseComp.BaseItemName}");
                sb.AppendLine($"  InternalName: {baseComp.InternalName}");
                sb.AppendLine();
            }

            if (item.TryGetComponent<Stats>(out var stats, false))
            {
                AppendStats(sb, "[StatsChangedByItems]", stats.StatsChangedByItems);
                AppendStats(sb, "[StatsChangedByBuffAndActions]", stats.StatsChangedByBuffAndActions);
            }

            if (item.TryGetComponent<ObjectMagicProperties>(out var magicProps, false))
            {
                sb.AppendLine("[ObjectMagicProperties]");
                sb.AppendLine($"  Rarity: {magicProps.Rarity}");
                AppendStats(sb, "  ModStats", magicProps.ModStats);
                AppendModNames(sb, "  ModNames", magicProps.ModNames);
                AppendMods(sb, "  Mods", magicProps.Mods);
            }

            if (item.TryGetComponent<Mods>(out var mods, false))
            {
                sb.AppendLine("[Mods]");
                sb.AppendLine($"  Rarity: {mods.Rarity}");
                AppendMods(sb, "  ImplicitMods", mods.ImplicitMods);
                AppendMods(sb, "  ExplicitMods", mods.ExplicitMods);
                AppendMods(sb, "  EnchantMods", mods.EnchantMods);
                AppendMods(sb, "  HellscapeMods", mods.HellscapeMods);
                this.AppendStatsFromModsOffset(sb, mods);
            }

            var components = GetComponentAddresses(item);
            sb.AppendLine("[Component Addresses]");
            if (components.Count == 0)
            {
                sb.AppendLine("  (none/reflection failed)");
            }
            else
            {
                foreach (var pair in components.OrderBy(pair => pair.Key, StringComparer.OrdinalIgnoreCase))
                {
                    sb.AppendLine($"  {pair.Key}: 0x{pair.Value.ToInt64():X}");
                }
            }

            sb.AppendLine();
            sb.AppendLine("[Raw Component Dumps]");
            var interestingComponents = new[]
            {
                "Base",
                "Mods",
                "ObjectMagicProperties",
                "Stats",
                "Map",
                "LocalStats",
                "Quality",
                "Stack",
            };

            foreach (var componentName in interestingComponents)
            {
                if (components.TryGetValue(componentName, out var address) && address != IntPtr.Zero)
                {
                    this.AppendRawMemoryDump(sb, componentName, address, 0x100);
                    if (this.TryReadMemory<IntPtr>(address + 0x10, out var detailsPtr) && IsReasonablePointer(detailsPtr))
                    {
                        this.AppendRawMemoryDump(sb, $"{componentName}+0x10 pointer target", detailsPtr, 0x100);
                    }
                }
            }

            sb.AppendLine();
        }

        private void AppendStatsFromModsOffset(StringBuilder sb, Mods mods)
        {
            try
            {
                var data = this.ReadMemory<GameOffsets.Objects.Components.ModsOffsets>(mods.Address);
                var stats = this.ReadStdVector<GameOffsets.Objects.Components.StatArrayStruct>(data.Details0.StatsFromMods);
                sb.AppendLine("  StatsFromMods raw vector:");
                if (stats.Length == 0)
                {
                    sb.AppendLine("    (none)");
                    return;
                }

                foreach (var stat in stats.OrderBy(stat => stat.key).Take(200))
                {
                    var key = (GameStats)stat.key;
                    sb.AppendLine($"    {key} ({stat.key}) = {stat.value}");
                }
            }
            catch (Exception ex)
            {
                sb.AppendLine($"  StatsFromMods raw vector: failed ({ex.Message})");
            }
        }

        private void AppendRawMemoryDump(StringBuilder sb, string label, IntPtr address, int byteCount)
        {
            sb.AppendLine($"  [{label}] 0x{address.ToInt64():X} ({byteCount:X} bytes)");
            for (var offset = 0; offset < byteCount; offset += 8)
            {
                var ptr = address + offset;
                var ok64 = this.TryReadMemory<long>(ptr, out var val64);
                var ok32a = this.TryReadMemory<int>(ptr, out var val32a);
                var ok32b = this.TryReadMemory<int>(ptr + 4, out var val32b);
                if (!ok64 && !ok32a && !ok32b)
                {
                    sb.AppendLine($"    +0x{offset:X3}: unreadable");
                    continue;
                }

                var marker = CorruptionProbeMarker(val32a, val32b);
                sb.AppendLine($"    +0x{offset:X3}: qword=0x{val64:X16} int32=({val32a}, {val32b}){marker}");
            }
        }

        private static string CorruptionProbeMarker(int left, int right)
        {
            var hits = new List<string>();
            AddCorruptionProbeHit(hits, left);
            AddCorruptionProbeHit(hits, right);
            return hits.Count == 0 ? string.Empty : $"  <-- {string.Join(", ", hits)}";
        }

        private static void AddCorruptionProbeHit(List<string> hits, int value)
        {
            if (value == (int)GameStats.map_is_corrupted)
            {
                hits.Add("map_is_corrupted id");
            }
            else if (value == (int)GameStats.map_is_corrupted_waystone)
            {
                hits.Add("map_is_corrupted_waystone id");
            }
            else if (value == (int)GameStats.map_corrupted_waystone_additional_mods_positive_)
            {
                hits.Add("map_corrupted_waystone_additional_mods_positive_ id");
            }
            else if (value == (int)GameStats.map_corrupted_waystone_world_area_is_random_map)
            {
                hits.Add("map_corrupted_waystone_world_area_is_random_map id");
            }
        }

        private static void AppendStats(StringBuilder sb, string title, Dictionary<GameStats, int> stats)
        {
            sb.AppendLine(title);
            if (stats == null || stats.Count == 0)
            {
                sb.AppendLine("  (none)");
                return;
            }

            foreach (var pair in stats.Where(pair => pair.Value != 0).OrderBy(pair => (int)pair.Key).Take(200))
            {
                sb.AppendLine($"  {pair.Key} ({(int)pair.Key}) = {pair.Value}");
            }
        }

        private static void AppendModNames(StringBuilder sb, string title, HashSet<string> modNames)
        {
            sb.AppendLine(title);
            if (modNames == null || modNames.Count == 0)
            {
                sb.AppendLine("    (none)");
                return;
            }

            foreach (var modName in modNames.OrderBy(name => name, StringComparer.OrdinalIgnoreCase).Take(200))
            {
                sb.AppendLine($"    {modName}");
            }
        }

        private static void AppendMods(StringBuilder sb, string title, List<(string name, (float value0, float value1) values)> mods)
        {
            sb.AppendLine(title);
            if (mods == null || mods.Count == 0)
            {
                sb.AppendLine("    (none)");
                return;
            }

            foreach (var mod in mods.Take(200))
            {
                sb.AppendLine($"    {mod.name}: ({mod.values.value0}, {mod.values.value1})");
            }
        }

        private static Dictionary<string, IntPtr> GetComponentAddresses(Item item)
        {
            var field = typeof(Entity).GetField("componentAddresses", BindingFlags.Instance | BindingFlags.NonPublic);
            if (field?.GetValue(item) is System.Collections.Concurrent.ConcurrentDictionary<string, IntPtr> dict)
            {
                return dict.ToDictionary(pair => pair.Key, pair => pair.Value, StringComparer.OrdinalIgnoreCase);
            }

            return new Dictionary<string, IntPtr>(StringComparer.OrdinalIgnoreCase);
        }

        private void DrawDebugCurrencyTarget(CurrencyKind kind, string label)
        {
            if (!this.latestCurrencies.TryGetValue(kind, out var slot))
            {
                ImGui.TextColored(new Vector4(1f, 0.35f, 0.35f, 1f), $"{label}: missing");
                return;
            }

            var name = GetItemNameOrFallback(slot.Item);
            ImGui.TextColored(new Vector4(0.35f, 1f, 0.35f, 1f),
                $"{label}: found | Name: {name} | Ptr: 0x{slot.ItemPointer.ToInt64():X} | Rect: {slot.Pos.X:0},{slot.Pos.Y:0} {slot.Size.X:0}x{slot.Size.Y:0}");
            ImGui.TextWrapped($"Path: {slot.Item.Path}");
        }

        private bool DrawSelectionControls()
        {
            var changed = false;

            if (ImGui.Button("Clear all"))
            {
                Array.Fill(this.Settings.SelectedInventorySlots, false);
                changed = true;
            }

            ImGui.SameLine();
            if (ImGui.Button("Select all"))
            {
                Array.Fill(this.Settings.SelectedInventorySlots, true);
                changed = true;
            }

            ImGui.SameLine();
            if (ImGui.Button("Left 5 columns"))
            {
                this.SelectColumns(0, 4);
                changed = true;
            }

            ImGui.SameLine();
            if (ImGui.Button("Right 5 columns"))
            {
                this.SelectColumns(7, 11);
                changed = true;
            }

            return changed;
        }

        private bool DrawSelectionGrid(bool interactive)
        {
            var changed = false;
            var cellSize = new Vector2(25f, 25f);
            ImGui.PushStyleVar(ImGuiStyleVar.ItemSpacing, new Vector2(3f, 3f));

            for (var row = 0; row < InventoryRows; row++)
            {
                for (var col = 0; col < InventoryColumns; col++)
                {
                    var index = row * InventoryColumns + col;
                    var selected = this.Settings.SelectedInventorySlots[index];
                    var color = selected ? this.Settings.SelectedSlotColor : new Vector4(0.18f, 0.20f, 0.22f, 0.95f);
                    ImGui.PushStyleColor(ImGuiCol.Button, color);
                    ImGui.PushStyleColor(ImGuiCol.ButtonHovered, selected ? new Vector4(0.25f, 0.80f, 0.30f, 1f) : new Vector4(0.32f, 0.35f, 0.38f, 1f));
                    ImGui.PushStyleColor(ImGuiCol.ButtonActive, selected ? new Vector4(0.12f, 0.48f, 0.16f, 1f) : new Vector4(0.12f, 0.13f, 0.14f, 1f));

                    if (ImGui.Button($"##WSCrafter_slot_{index}", cellSize) && interactive)
                    {
                        this.Settings.SelectedInventorySlots[index] = !selected;
                        changed = true;
                    }

                    ImGui.PopStyleColor(3);

                    if (ImGui.IsItemHovered())
                    {
                        ImGui.SetTooltip($"Column {col}, Row {row}");
                    }

                    if (col < InventoryColumns - 1)
                    {
                        ImGui.SameLine();
                    }
                }
            }

            ImGui.PopStyleVar();

            if (changed)
            {
                this.SaveSettings();
            }

            return changed;
        }

        private void DrawOverlayHighlights()
        {
            var fg = ImGui.GetForegroundDrawList();

            if (this.Settings.ShowCurrencyHighlights)
            {
                foreach (var (kind, slot) in this.latestCurrencies)
                {
                    this.DrawSlotBox(fg, slot.Pos, slot.Size, this.Settings.CurrencyColor, kind.ToString());
                }
            }

            if (!this.Settings.ShowInventoryHighlights)
            {
                return;
            }

            foreach (var slot in this.latestCraftingSlots)
            {
                var color = slot.State switch
                {
                    CraftingState.Ready => this.Settings.ReadyMapColor,
                    CraftingState.MissingCurrency => this.Settings.MissingMapColor,
                    _ => this.Settings.PendingCraftColor,
                };

                var label = slot.State == CraftingState.Scanning ? "..." : slot.NeededCurrency switch
                {
                    CurrencyKind.Alchemy => "Alch",
                    CurrencyKind.Exalted => $"Ex {slot.ExplicitMods}",
                    CurrencyKind.Vaal => "Vaal",
                    _ => "Done",
                };
                this.DrawSlotBox(fg, slot.Slot.Pos, slot.Slot.Size, color, label);
            }
        }

        private void DrawAutomationStatusOverlay()
        {
            if (!this.automationActive)
            {
                return;
            }

            var draw = ImGui.GetForegroundDrawList();
            var text = $"WSCrafter: {this.automationStatus}";
            var pos = new Vector2(24f, 120f);
            var textSize = ImGui.CalcTextSize(text);
            draw.AddRectFilled(pos - new Vector2(8f, 5f), pos + textSize + new Vector2(8f, 5f), 0xCC000000u, 4f);
            draw.AddText(pos, 0xFFFFFFFFu, text);
        }

        private void DrawSlotBox(ImDrawListPtr drawList, Vector2 pos, Vector2 size, Vector4 color, string label)
        {
            var u32 = ImGui.ColorConvertFloat4ToU32(color);
            drawList.AddRect(pos, pos + size, u32, 0f, ImDrawFlags.None, this.Settings.BorderThickness);

            var font = ImGui.GetFont();
            var fontSize = ImGui.GetFontSize();
            var labelSize = ImGui.CalcTextSize(label);
            var labelPos = pos + new Vector2(2f, Math.Max(0f, size.Y - fontSize - 2f));
            drawList.AddRectFilled(labelPos - new Vector2(2f, 1f), labelPos + new Vector2(labelSize.X + 4f, fontSize + 1f), 0xB0000000u, 3f);
            drawList.AddText(font, fontSize, labelPos, 0xFFFFFFFFu, label);
        }

        private IEnumerable<SlotInfo?> ScanDirectChildItemSlots(IntPtr gridRoot)
        {
            if (gridRoot == IntPtr.Zero)
            {
                yield break;
            }

            if (!PluginUiElementReflection.TryGetAbsoluteRect(gridRoot, out var gridPos, out var gridSize) ||
                gridSize.X <= 0f || gridSize.Y <= 0f)
            {
                yield break;
            }

            var cellSize = new Vector2(gridSize.X / InventoryColumns, gridSize.Y / InventoryRows);
            if (cellSize.X <= 0f || cellSize.Y <= 0f)
            {
                yield break;
            }

            var rootOff = this.ReadMemory<UiElementBaseOffset>(gridRoot);
            var slots = this.ReadStdVector<IntPtr>(rootOff.ChildrensPtr);
            for (var i = 0; i < slots.Length; i++)
            {
                yield return null;
                var slotAddr = slots[i];
                if (slotAddr == IntPtr.Zero || !this.IsElementVisible(slotAddr))
                {
                    continue;
                }

                if (!PluginUiElementReflection.TryGetAbsoluteRect(slotAddr, out var pos, out var size) || size.X <= 0f || size.Y <= 0f)
                {
                    continue;
                }

                if (!this.TryReadMemory<IntPtr>(slotAddr + KnownItemPointerOffset, out var itemAddr) ||
                    !IsReasonablePointer(itemAddr) || !this.IsValidItemEntity(itemAddr))
                {
                    continue;
                }
                var item = ReadFreshItem(itemAddr);
                if (item == null)
                {
                    continue;
                }

                var slotIndex = TryGetInventorySlotIndexFromPosition(pos, size, gridPos, cellSize);
                if (slotIndex < 0)
                {
                    continue;
                }

                yield return new SlotInfo(slotAddr, itemAddr, pos, size, item, slotIndex);
            }
        }

        private static int TryGetInventorySlotIndexFromPosition(Vector2 pos, Vector2 size, Vector2 gridPos, Vector2 cellSize)
        {
            var center = pos + (size * 0.5f);
            var relative = center - gridPos;
            var column = (int)MathF.Floor(relative.X / cellSize.X);
            var row = (int)MathF.Floor(relative.Y / cellSize.Y);

            if (column < 0 || column >= InventoryColumns || row < 0 || row >= InventoryRows)
            {
                return -1;
            }

            return row * InventoryColumns + column;
        }

        private IEnumerable<SlotInfo?> ScanItemSlots(IntPtr panelAddr)
        {
            if (panelAddr == IntPtr.Zero)
            {
                yield break;
            }

            var queue = new Queue<(IntPtr Address, int[] Path)>();
            var visited = new HashSet<IntPtr>();
            queue.Enqueue((panelAddr, []));

            while (queue.Count > 0 && visited.Count < 5000)
            {
                yield return null;
                var (el, path) = queue.Dequeue();
                if (el == IntPtr.Zero || !visited.Add(el))
                {
                    continue;
                }
                this.currencyElementsVisited++;

                UiElementBaseOffset off;
                try
                {
                    off = this.ReadMemory<UiElementBaseOffset>(el);
                }
                catch
                {
                    continue;
                }

                if (!UiElementBaseFuncs.IsVisibleChecker(off.Flags))
                {
                    continue;
                }

                if (path.Length < 64)
                {
                    var children = this.ReadStdVector<IntPtr>(off.ChildrensPtr);
                    for (int i = 0; i < children.Length && queue.Count + visited.Count < 5000; i++)
                    {
                        queue.Enqueue((children[i], [.. path, i]));
                        yield return null;
                    }
                }

                // Verified against live currency and inventory slots: item entity at +0x4E0.
                if (!this.TryReadMemory<IntPtr>(el + KnownItemPointerOffset, out var itemAddr) ||
                    !IsReasonablePointer(itemAddr) || !this.IsValidItemEntity(itemAddr))
                {
                    continue;
                }
                this.currencyPointersValidated++;

                var item = ReadFreshItem(itemAddr);
                if (item == null || string.IsNullOrEmpty(item.Path) || !item.Path.StartsWith("Metadata/Items", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                if (!PluginUiElementReflection.TryGetAbsoluteRect(el, out var pos, out var size))
                {
                    this.currencyRectFailures++;
                    continue;
                }

                yield return new SlotInfo(el, itemAddr, pos, size, item, -1)
                {
                    Panel = panelAddr,
                    ChildPath = path,
                };
            }
        }

        // Crafting can replace an item entity or its UI element. Check the original
        // child first, then find its replacement by position in the same grid.
        private CraftingSlot? ReadTarget(SlotInfo previous, bool allowReplacement)
        {
            var root = this.ReadMemory<UiElementBaseOffset>(this.latestInventoryGridRoot);
            var children = this.ReadStdVector<IntPtr>(root.ChildrensPtr);
            var element = previous.UiElement;
            if (!children.Contains(element) || !AtTarget(element))
            {
                if (!allowReplacement || children.Length > 128)
                {
                    return null;
                }

                element = Array.Find(children, AtTarget);
            }

            if (element == IntPtr.Zero ||
                !this.TryReadMemory<IntPtr>(element + KnownItemPointerOffset, out var ptr) ||
                (!allowReplacement && ptr != previous.ItemPointer) ||
                !IsReasonablePointer(ptr) || !this.IsValidItemEntity(ptr))
            {
                return null;
            }

            var item = ReadFreshItem(ptr);
            if (item == null || !IsWaystoneLike(item) || !item.TryGetComponent<Mods>(out _))
            {
                return null;
            }

            return this.BuildCraftingSlot(previous with { UiElement = element, ItemPointer = ptr, Item = item });

            bool AtTarget(IntPtr address) =>
                PluginUiElementReflection.TryGetAbsoluteRect(address, out var pos, out var size) &&
                Vector2.DistanceSquared(pos + size * 0.5f, previous.Center) <= 4 &&
                Vector2.DistanceSquared(size, previous.Size) <= 4;
        }

        private bool CheckCurrency()
        {
            return this.latestCurrencies.TryGetValue(this.pendingCurrencyKind, out var slot) &&
                   Vector2.DistanceSquared(slot.Center, this.pendingCurrencyCenter) <= 4 &&
                   this.RefreshCurrencySlot(this.pendingCurrencyKind, slot);
        }

        private bool RefreshCurrencySlot(CurrencyKind expected, SlotInfo slot)
        {
            // Spending an orb can replace both the UI child and its item pointer.
            // Follow only the recorded child indices from the live panel. Never
            // click a different kind of orb or a stack that moved on screen.
            var element = this.ResolvePath(slot.Panel, slot.ChildPath);
            if (element == IntPtr.Zero ||
                !PluginUiElementReflection.TryGetAbsoluteRect(element, out var pos, out var size) ||
                Vector2.DistanceSquared(pos + size * 0.5f, slot.Center) > 4 ||
                !this.TryReadMemory<IntPtr>(element + KnownItemPointerOffset, out var ptr) ||
                !IsReasonablePointer(ptr) || !this.IsValidItemEntity(ptr))
            {
                return false;
            }

            var item = ReadFreshItem(ptr);
            if (item == null || !TryGetCurrencyKind(item, out var kind) || kind != expected)
            {
                return false;
            }

            if (this.automationActive && slot.UiElement != element)
            {
                this.TraceRun($"Refreshed {kind} stack at the same position.");
            }
            this.latestCurrencies[kind] = slot with { UiElement = element, ItemPointer = ptr, Item = item };
            return true;
        }

        private bool IsValidItemEntity(IntPtr address)
        {
            try
            {
                return PluginUiElementReflection.TryValidateItemAddress(address, out _, out _);
            }
            catch
            {
                return false;
            }
        }

        private bool InitReflection()
        {
            try
            {
                var handleProp = Core.Process.GetType().GetProperty("Handle", BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public);
                this.handleObj = handleProp?.GetValue(Core.Process);
                if (this.handleObj is not SafeHandle handle || handle.IsClosed || handle.IsInvalid)
                {
                    this.handleObj = null;
                    return false;
                }
                return true;
            }
            catch
            {
                return false;
            }
        }

        private T ReadMemory<T>(IntPtr address)
            where T : unmanaged
        {
            return Core.Process.TryRead<T>(address, out var result) ? result : default;
        }

        private bool TryReadMemory<T>(IntPtr address, out T result)
            where T : unmanaged
        {
            return Core.Process.TryRead(address, out result);
        }

        private T[] ReadStdVector<T>(StdVector nativeContainer)
            where T : unmanaged
        {
            if (this.handleObj == null)
            {
                return Array.Empty<T>();
            }

            var bytes = nativeContainer.Last.ToInt64() - nativeContainer.First.ToInt64();
            if (bytes <= 0 || bytes > 4096L * Marshal.SizeOf<T>())
            {
                return Array.Empty<T>();
            }

            if (!this.readStdVectorMethods.TryGetValue(typeof(T), out var method))
            {
                var genericMethod = this.handleObj.GetType()
                    .GetMethods(BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public)
                    .First(m => m.Name == "ReadStdVector" && m.IsGenericMethod);
                method = genericMethod.MakeGenericMethod(typeof(T));
                this.readStdVectorMethods[typeof(T)] = method;
            }

            return (T[])method.Invoke(this.handleObj, new object[] { nativeContainer })!;
        }

        private IntPtr ResolvePath(IntPtr root, int[] path)
        {
            var current = root;
            foreach (var index in path)
            {
                if (current == IntPtr.Zero)
                {
                    return IntPtr.Zero;
                }

                UiElementBaseOffset off;
                try
                {
                    off = this.ReadMemory<UiElementBaseOffset>(current);
                }
                catch
                {
                    return IntPtr.Zero;
                }

                var children = this.ReadStdVector<IntPtr>(off.ChildrensPtr);
                if (index < 0 || index >= children.Length)
                {
                    return IntPtr.Zero;
                }

                current = children[index];
            }

            return current;
        }

        private bool IsElementVisible(IntPtr element)
        {
            if (element == IntPtr.Zero)
            {
                return false;
            }

            try
            {
                var off = this.ReadMemory<UiElementBaseOffset>(element);
                return UiElementBaseFuncs.IsVisibleChecker(off.Flags);
            }
            catch
            {
                return false;
            }
        }

        private void SelectColumns(int firstColumn, int lastColumn)
        {
            Array.Fill(this.Settings.SelectedInventorySlots, false);
            for (var row = 0; row < InventoryRows; row++)
            {
                for (var col = firstColumn; col <= lastColumn; col++)
                {
                    this.Settings.SelectedInventorySlots[row * InventoryColumns + col] = true;
                }
            }
        }

        private void NormalizeSettings()
        {
            if (this.Settings.SelectedInventorySlots == null || this.Settings.SelectedInventorySlots.Length != InventorySlots)
            {
                var existing = this.Settings.SelectedInventorySlots ?? Array.Empty<bool>();
                this.Settings.SelectedInventorySlots = new bool[InventorySlots];
                for (var i = 0; i < this.Settings.SelectedInventorySlots.Length; i++)
                {
                    this.Settings.SelectedInventorySlots[i] = i < existing.Length ? existing[i] : true;
                }
            }

            this.Settings.TargetExplicitMods = Math.Clamp(this.Settings.TargetExplicitMods, 1, 6);
            this.Settings.AutomationStartDelaySeconds = Math.Clamp(this.Settings.AutomationStartDelaySeconds, 0.5f, 5f);
            this.Settings.AutomationClickDelayMs = Math.Clamp(this.Settings.AutomationClickDelayMs, 50, 500);
            this.Settings.AutomationStepDelayMs = Math.Clamp(this.Settings.AutomationStepDelayMs, 150, 1500);
            this.Settings.AutomationItemUpdateTimeoutMs = Math.Clamp(this.Settings.AutomationItemUpdateTimeoutMs, 500, 5000);
        }

        private static bool IsWaystoneLike(Item item)
        {
            var path = item.Path ?? string.Empty;
            if (path.Contains("Waystone", StringComparison.OrdinalIgnoreCase) ||
                path.Contains("MapKey", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }

            return TryGetItemName(item, out var name) && name.Contains("Waystone", StringComparison.OrdinalIgnoreCase);
        }

        private bool IsCraftingComplete(SlotInfo slot)
        {
            return this.IsCorrupted(slot.Item);
        }

        private bool IsCorrupted(Item item)
        {
            if (this.HasBaseCorruptedFlag(item))
            {
                return true;
            }

            if (item.TryGetComponent<Stats>(out var stats, false) &&
                (HasPositiveStat(stats.StatsChangedByItems, GameStats.map_is_corrupted) ||
                 HasPositiveStat(stats.StatsChangedByItems, GameStats.map_is_corrupted_waystone) ||
                 HasPositiveStat(stats.StatsChangedByBuffAndActions, GameStats.map_is_corrupted) ||
                 HasPositiveStat(stats.StatsChangedByBuffAndActions, GameStats.map_is_corrupted_waystone)))
            {
                return true;
            }

            if (item.TryGetComponent<ObjectMagicProperties>(out var magicProps, false) &&
                (HasPositiveStat(magicProps.ModStats, GameStats.map_is_corrupted) ||
                 HasPositiveStat(magicProps.ModStats, GameStats.map_is_corrupted_waystone) ||
                 HasPositiveStat(magicProps.ModStats, GameStats.map_corrupted_waystone_additional_mods_positive_) ||
                 HasPositiveStat(magicProps.ModStats, GameStats.map_corrupted_waystone_world_area_is_random_map) ||
                 magicProps.ModNames.Any(x => x.Contains("corrupt", StringComparison.OrdinalIgnoreCase))))
            {
                return true;
            }

            if (item.TryGetComponent<Mods>(out var mods, false))
            {
                return mods.ImplicitMods.Any(x => x.name.Contains("corrupted", StringComparison.OrdinalIgnoreCase)) ||
                       mods.ExplicitMods.Any(x => x.name.Contains("corrupted", StringComparison.OrdinalIgnoreCase)) ||
                       mods.EnchantMods.Any(x => x.name.Contains("corrupted", StringComparison.OrdinalIgnoreCase)) ||
                       mods.HellscapeMods.Any(x => x.name.Contains("corrupted", StringComparison.OrdinalIgnoreCase));
            }

            return false;
        }

        private string GetCorruptionEvidence(Item item)
        {
            var evidence = new List<string>();

            if (TryReadBaseItemFlags(item, this.ReadMemory<long>, out var baseFlags))
            {
                evidence.Add($"Base+0xC0=0x{baseFlags:X16}");
            }

            if (item.TryGetComponent<Stats>(out var stats, false))
            {
                AddCorruptionStats(evidence, "Stats.Items", stats.StatsChangedByItems);
                AddCorruptionStats(evidence, "Stats.Buffs", stats.StatsChangedByBuffAndActions);
            }

            if (item.TryGetComponent<ObjectMagicProperties>(out var magicProps, false))
            {
                AddCorruptionStats(evidence, "OMP", magicProps.ModStats);
                evidence.AddRange(magicProps.ModNames
                    .Where(name => name.Contains("corrupt", StringComparison.OrdinalIgnoreCase))
                    .Select(name => $"OMP.Mod:{name}")
                    .Take(8));
            }

            if (item.TryGetComponent<Mods>(out var mods, false))
            {
                AddCorruptionModNames(evidence, "Implicit", mods.ImplicitMods);
                AddCorruptionModNames(evidence, "Explicit", mods.ExplicitMods);
                AddCorruptionModNames(evidence, "Enchant", mods.EnchantMods);
                AddCorruptionModNames(evidence, "Hellscape", mods.HellscapeMods);
            }

            return evidence.Count == 0 ? "(none)" : string.Join(" | ", evidence.Take(12));
        }

        private bool HasBaseCorruptedFlag(Item item)
        {
            return TryReadBaseItemFlags(item, this.ReadMemory<long>, out var flags) &&
                   (flags & 0x0100000000000000L) != 0;
        }

        private static bool TryReadBaseItemFlags(Item item, Func<IntPtr, long> readInt64, out long flags)
        {
            flags = 0;
            if (!item.TryGetComponent<Base>(out var baseComponent, false) || baseComponent.Address == IntPtr.Zero)
            {
                return false;
            }

            try
            {
                flags = readInt64(baseComponent.Address + 0xC0);
                return true;
            }
            catch
            {
                flags = 0;
                return false;
            }
        }

        private static void AddCorruptionStats(List<string> evidence, string source, Dictionary<GameStats, int> stats)
        {
            if (stats == null)
            {
                return;
            }

            evidence.AddRange(stats
                .Where(pair => pair.Value != 0 && pair.Key.ToString().Contains("corrupt", StringComparison.OrdinalIgnoreCase))
                .Select(pair => $"{source}.{pair.Key}={pair.Value}")
                .Take(8));
        }

        private static void AddCorruptionModNames(List<string> evidence, string source, List<(string name, (float value0, float value1) values)> mods)
        {
            evidence.AddRange(mods
                .Where(mod => mod.name.Contains("corrupt", StringComparison.OrdinalIgnoreCase))
                .Select(mod => $"{source}:{mod.name}")
                .Take(8));
        }

        private static bool HasPositiveStat(Dictionary<GameStats, int> stats, GameStats stat)
        {
            return stats != null && stats.TryGetValue(stat, out var value) && value > 0;
        }

        private static bool IsBelowRare(Rarity rarity)
        {
            return rarity == Rarity.Normal || rarity == Rarity.Magic;
        }

        private static bool TryGetCurrencyKind(Item item, out CurrencyKind kind)
        {
            kind = CurrencyKind.Alchemy;
            var path = item.Path ?? string.Empty;
            TryGetItemName(item, out var name);
            var internalName = item.TryGetComponent<Base>(out var itemBase) ? itemBase.InternalName : string.Empty;
            // Greater and Perfect Exalted Orbs have the same prefix plus a tier
            // suffix. Never substitute them for a depleted ordinary stack.
            if (path.StartsWith("Metadata/Items/Currency/", StringComparison.OrdinalIgnoreCase))
            {
                var id = path[(path.LastIndexOf('/') + 1)..];
                if (id.StartsWith("CurrencyAddModToRare", StringComparison.OrdinalIgnoreCase) &&
                    !id.Equals("CurrencyAddModToRare", StringComparison.OrdinalIgnoreCase))
                {
                    return false;
                }
            }

            var combined = $"{name} {path} {internalName}";

            if (combined.Contains("Orb of Alchemy", StringComparison.OrdinalIgnoreCase) ||
                combined.Contains("AlchemyOrb", StringComparison.OrdinalIgnoreCase) ||
                combined.Contains("CurrencyUpgradeToRare", StringComparison.OrdinalIgnoreCase))
            {
                kind = CurrencyKind.Alchemy;
                return true;
            }

            if (combined.Contains("Exalted Orb", StringComparison.OrdinalIgnoreCase) ||
                combined.Contains("ExaltedOrb", StringComparison.OrdinalIgnoreCase) ||
                combined.Contains("CurrencyAddModToRare", StringComparison.OrdinalIgnoreCase))
            {
                kind = CurrencyKind.Exalted;
                return true;
            }

            if (combined.Contains("Vaal Orb", StringComparison.OrdinalIgnoreCase) ||
                combined.Contains("VaalOrb", StringComparison.OrdinalIgnoreCase) ||
                combined.Contains("CurrencyCorrupt", StringComparison.OrdinalIgnoreCase))
            {
                kind = CurrencyKind.Vaal;
                return true;
            }

            return false;
        }

        private static bool TryGetItemName(Item item, out string name)
        {
            name = string.Empty;
            if (item.TryGetComponent<Base>(out var baseComponent))
            {
                name = baseComponent.BaseItemName?.Trim() ?? string.Empty;
                return !string.IsNullOrWhiteSpace(name);
            }

            return false;
        }

        private static string GetItemNameOrFallback(Item item)
        {
            return TryGetItemName(item, out var name) ? name : "(no BaseItemName)";
        }

        private static bool LooksCurrencyLike(Item item, string name)
        {
            var path = item.Path ?? string.Empty;
            var combined = $"{name} {path}";
            return combined.Contains("Currency", StringComparison.OrdinalIgnoreCase) ||
                   combined.Contains("Orb", StringComparison.OrdinalIgnoreCase);
        }

        private static Item? ReadFreshItem(IntPtr itemAddress)
        {
            if (itemAddress == IntPtr.Zero)
            {
                return null;
            }

            try
            {
                return Activator.CreateInstance(
                    typeof(Item),
                    BindingFlags.Instance | BindingFlags.NonPublic,
                    null,
                    new object[] { itemAddress },
                    null) as Item;
            }
            catch
            {
                return null;
            }
        }

        private static bool IsReasonablePointer(IntPtr ptr)
        {
            var value = (ulong)ptr.ToInt64();
            return ptr != IntPtr.Zero && value >= 0x10000 && value <= 0x7FFFFFFFFFFF;
        }

        private enum CurrencyKind
        {
            Alchemy,
            Exalted,
            Vaal,
        }

        private enum CraftingState
        {
            Ready,
            NeedsAlchemy,
            NeedsExalted,
            NeedsVaal,
            MissingCurrency,
            Scanning,
        }

        private enum AutomationPhase
        {
            Idle,
            PrepareStep,
            RightClickCurrency,
            MoveToWaystone,
            LeftClickWaystone,
            WaitForItemUpdate,
        }

        private sealed record CraftingSlot(SlotInfo Slot, string Name, Rarity Rarity, int ExplicitMods, CraftingState State, string NextStep, CurrencyKind? NeededCurrency);

        private sealed record CurrencyDebugInfo(string Kind, bool IsTargetMatch, string Name, string Path, SlotInfo Slot);

        private sealed record SlotInfo(IntPtr UiElement, IntPtr ItemPointer, Vector2 Pos, Vector2 Size, Item Item, int Index)
        {
            public IntPtr Panel { get; init; }
            public int[] ChildPath { get; init; } = [];

            public int Row => this.Index >= 0 ? this.Index / InventoryColumns : -1;

            public int Column => this.Index >= 0 ? this.Index % InventoryColumns : -1;

            public Vector2 Center => this.Pos + (this.Size * 0.5f);
        }

        private static class NativeMouse
        {
            private const int MouseeventfLeftdown = 0x0002;
            private const int MouseeventfLeftup = 0x0004;
            private const int MouseeventfRightdown = 0x0008;
            private const int MouseeventfRightup = 0x0010;
            private const byte VkShift = 0x10;
            private const uint KeyeventfKeyup = 0x0002;

            private static bool isShiftHeld;

            public static bool TryGetClientArea(IntPtr window, out Rectangle area)
            {
                area = Rectangle.Empty;
                var origin = Point.Empty;
                if (window == IntPtr.Zero || window != GetForegroundWindow() || IsIconic(window) ||
                    !GetClientRect(window, out var rect) || !ClientToScreen(window, ref origin))
                {
                    return false;
                }

                area = new Rectangle(origin.X, origin.Y, rect.Right, rect.Bottom);
                return area.Width > 0 && area.Height > 0;
            }

            // GameHelper already applies UI scaling and horizontal culling. Only
            // mouse input needs the signed desktop origin, including window chrome.
            private static bool TryScreenPoint(IntPtr window, Rectangle expected, Vector2 center, out Point point)
            {
                point = default;
                if (!TryGetClientArea(window, out var client) || client != expected ||
                    !float.IsFinite(center.X) || !float.IsFinite(center.Y) ||
                    center.X < 0 || center.Y < 0 || center.X >= client.Width || center.Y >= client.Height)
                {
                    return false;
                }

                point = new Point(client.X + (int)MathF.Round(center.X), client.Y + (int)MathF.Round(center.Y));
                return client.Contains(point);
            }

            public static bool Move(IntPtr window, Rectangle client, Vector2 center) =>
                TryScreenPoint(window, client, center, out var point) && SetCursorPos(point.X, point.Y);

            public static bool TryClick(IntPtr window, Rectangle client, Vector2 center, bool right)
            {
                if (!TryScreenPoint(window, client, center, out var point) ||
                    !GetCursorPos(out var cursor) || !client.Contains(cursor) ||
                    Vector2.DistanceSquared(new Vector2(cursor.X, cursor.Y), new Vector2(point.X, point.Y)) > 4)
                {
                    return false;
                }

                // Cursor settling is scheduled across frames. Send down/up together
                // so a disable, focus change or exception cannot strand a held button.
                mouse_event(right ? MouseeventfRightdown : MouseeventfLeftdown, 0, 0, 0, 0);
                mouse_event(right ? MouseeventfRightup : MouseeventfLeftup, 0, 0, 0, 0);
                return true;
            }

            public static void SetShiftState(bool down)
            {
                if (down && !isShiftHeld)
                {
                    keybd_event(VkShift, 0, 0, UIntPtr.Zero);
                    isShiftHeld = true;
                }
                else if (!down && isShiftHeld)
                {
                    keybd_event(VkShift, 0, KeyeventfKeyup, UIntPtr.Zero);
                    isShiftHeld = false;
                }
            }

            public static bool IsKeyDown(int virtualKey)
            {
                return (GetAsyncKeyState(virtualKey) & 0x8000) != 0;
            }

            public static void FocusWindow(IntPtr windowHandle)
            {
                if (windowHandle != IntPtr.Zero)
                {
                    SetForegroundWindow(windowHandle);
                }
            }

            [StructLayout(LayoutKind.Sequential)]
            private struct ClientRect
            {
                public int Left, Top, Right, Bottom;
            }

            [DllImport("user32.dll")]
            private static extern IntPtr GetForegroundWindow();

            [DllImport("user32.dll")]
            private static extern bool IsIconic(IntPtr window);

            [DllImport("user32.dll")]
            private static extern bool GetClientRect(IntPtr window, out ClientRect rect);

            [DllImport("user32.dll")]
            private static extern bool ClientToScreen(IntPtr window, ref Point point);

            [DllImport("user32.dll")]
            private static extern bool GetCursorPos(out Point point);

            [DllImport("user32.dll")]
            private static extern bool SetCursorPos(int x, int y);

            [DllImport("user32.dll")]
            private static extern bool SetForegroundWindow(IntPtr hWnd);

            [DllImport("user32.dll")]
            private static extern short GetAsyncKeyState(int vKey);

            [DllImport("user32.dll")]
            private static extern void mouse_event(int dwFlags, int dx, int dy, int cButtons, int dwExtraInfo);

            [DllImport("user32.dll")]
            private static extern void keybd_event(byte bVk, byte bScan, uint dwFlags, UIntPtr dwExtraInfo);
        }
    }
}
