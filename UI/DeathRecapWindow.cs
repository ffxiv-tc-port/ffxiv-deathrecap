using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Numerics;
using System.Runtime.CompilerServices;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface;
using Dalamud.Interface.Components;
using Dalamud.Interface.Textures.TextureWraps;
using Dalamud.Interface.Utility;
using Dalamud.Interface.Windowing;
using DeathRecap.Events;
using FFXIVClientStructs.FFXIV.Client.Game;
using Newtonsoft.Json;
using Status = Lumina.Excel.Sheets.Status;

namespace DeathRecap.UI;

public class DeathRecapWindow : Window {
    private const uint ColorOverlayHealed = 0x50FFFFFFu;
    private const uint ColorOverlayDamageTaken = 0x50000000u;
    private const uint ColorBarrier = 0xFF33FFFF;
    private const uint ColorHp = 0xFF058837;
    private const uint ColorHealingText = 0xFF99fad1;
    private const uint ColorDamage = 0xFF6680e6;
    private const uint ColorMagicDamage = 0xFFbe9925;
    private const uint ColorPhysicalDamage = 0xFF4aa3ff;
    private const uint ColorAction = 0xFFf0a8b8;
    private const uint ColorGrey = 0xFF808080;
    private const uint ColorDarkGrey = 0xFF303030;
    private const uint ColorAutoClose = 0xFF4AC0FF;

    private readonly DeathRecapPlugin plugin;

    private bool hasShownTip;

    private string? lastDrawError;

    /// <summary>
    /// 自動關閉的截止時刻（<see cref="Environment.TickCount64"/>）。0 代表沒有在倒數。
    /// </summary>
    private long autoCloseAt;

    // 每筆事件畫出來的文字與狀態欄只由事件本身決定（事件與快照建立後不再修改）：算一次留著，之後每幀重用。
    // 鍵是事件物件本身（弱參照，比的是同一個物件不是內容），死亡記錄被清掉時跟著消失。
    private readonly ConditionalWeakTable<CombatEvent, RowCache> rowCaches = new();

    // 數字格式跟著目前文化走：文化物件一換就整份重算。
    private CultureInfo? rowCacheCulture;

    private sealed class RowCache {
        public string? Time;
        public DateTime TimeDeath;
        public string? Amount;
        public uint AmountTotal;
        public string? Hp;
        public StatusCell[]? Statuses;
    }

    // 狀態欄的一格。Separator＝兩組狀態之間的「|」，其餘欄位不用；否則是一個狀態圖示。
    private readonly record struct StatusCell(bool Separator, uint Icon, uint Stack, Status Status);

    public DeathRecapWindow(DeathRecapPlugin plugin) : base("死亡回顧") {
        this.plugin = plugin;

        SizeCondition = ImGuiCond.FirstUseEver;
    }

    // 只在第一次開啟時套用（FirstUseEver）；在 PreDraw 算才拿得到當下字級。
    public override void PreDraw() {
        Size = UiScale.WindowSize(800, 350);
        base.PreDraw();
    }

    public ulong SelectedPlayer { get; internal set; }

    public int SelectedDeath { get; internal set; }

    /// <summary>
    /// 開始（或重設）自動關閉倒數。只有「死亡時自動開啟死亡回顧」這條路徑該呼叫。
    /// 重複呼叫是重設成完整秒數，不會累加。
    /// </summary>
    public void BeginAutoCloseCountdown() {
        var seconds = plugin.Configuration.AutoCloseSeconds;
        autoCloseAt = plugin.Configuration.AutoCloseAutoShownWindow && seconds > 0 ? Environment.TickCount64 + seconds * 1000L : 0;
    }

    /// <summary>
    /// 取消自動關閉倒數。使用者主動開啟或操作視窗時呼叫。
    /// </summary>
    public void CancelAutoCloseCountdown() => autoCloseAt = 0;

    /// <summary>
    /// 判斷使用者這一幀是不是真的在「操作」這個視窗（含子視窗）。單純把滑鼠掠過去不算。
    /// </summary>
    private static bool IsUserInteracting() {
        const ImGuiHoveredFlags flags = ImGuiHoveredFlags.RootAndChildWindows | ImGuiHoveredFlags.AllowWhenBlockedByActiveItem |
                                        ImGuiHoveredFlags.AllowWhenBlockedByPopup;
        if (!ImGui.IsWindowHovered(flags))
            return false;

        if (ImGui.IsMouseClicked(ImGuiMouseButton.Left) || ImGui.IsMouseClicked(ImGuiMouseButton.Right) ||
            ImGui.IsMouseClicked(ImGuiMouseButton.Middle))
            return true;

        var io = ImGui.GetIO();
        return io.MouseWheel != 0 || io.MouseWheelH != 0;
    }

    /// <summary>
    /// 每幀在 Draw 內推進倒數：被操作就取消，時間到就關窗。不另開 timer。
    /// </summary>
    private void UpdateAutoClose() {
        if (autoCloseAt == 0)
            return;

        if (IsUserInteracting()) {
            autoCloseAt = 0;
            return;
        }

        if (Environment.TickCount64 >= autoCloseAt) {
            autoCloseAt = 0;
            IsOpen = false;
        }
    }

    /// <summary>
    /// 倒數中要顯示在標題列右側的字樣，沒在倒數時回傳 null。
    /// </summary>
    private string? GetAutoCloseLabel() {
        if (autoCloseAt == 0)
            return null;

        var remainingMs = autoCloseAt - Environment.TickCount64;
        var remaining = (int)Math.Ceiling(Math.Max(remainingMs, 0) / 1000d);
        return $"{remaining} 秒後自動關閉";
    }

    public override void Draw() {
        try {
            UpdateAutoClose();

            if (!plugin.DeathsPerPlayer.TryGetValue(SelectedPlayer, out var deaths))
                deaths = new List<Death>();

            if (SelectedDeath < 0 || SelectedDeath >= deaths.Count)
                SelectedDeath = 0;

            var death = deaths.Count > SelectedDeath ? deaths[deaths.Count - 1 - SelectedDeath] : null;

            DrawPlayerSelection(deaths.FirstOrDefault()?.PlayerName);

            ImGui.SameLine(0, 15);
            var filterDisabled = plugin.Configuration.ShowCombatHistogram;
            if (filterDisabled)
                ImGui.BeginDisabled();
            if (ImGuiComponents.IconButton("FilterButton", FontAwesomeIcon.Filter))
                ImGui.OpenPopup("death_recap_filter");
            if (filterDisabled)
                ImGui.EndDisabled();
            if (ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenDisabled)) {
                ImGui.SetTooltip("篩選事件");
            }

            if (ImGui.BeginPopup("death_recap_filter")) {
                ImGui.TextUnformatted("事件篩選");

                void FlagCheckbox(string label, EventFilter flag) {
                    var b = plugin.Configuration.EventFilter.HasFlag(flag);
                    if (!ImGui.Checkbox(label, ref b))
                        return;
                    if (b)
                        plugin.Configuration.EventFilter |= flag;
                    else
                        plugin.Configuration.EventFilter &= ~flag;
                    plugin.Configuration.Save();
                }

                FlagCheckbox("顯示傷害", EventFilter.Damage);
                FlagCheckbox("顯示治療", EventFilter.Healing);
                FlagCheckbox("顯示減益效果", EventFilter.Debuffs);
                FlagCheckbox("顯示增益效果", EventFilter.Buffs);
                ImGui.EndPopup();
            }

            ImGui.SameLine(0, 15);
            if (ImGuiComponents.IconButton("Histogram Button", plugin.Configuration.ShowCombatHistogram ? FontAwesomeIcon.Table : FontAwesomeIcon.ChartBar)) {
                plugin.Configuration.ShowCombatHistogram ^= true;
                plugin.Configuration.Save();
            }

            if (ImGui.IsItemHovered()) {
                ImGui.SetTooltip(plugin.Configuration.ShowCombatHistogram ? "切換至詳細檢視" : "切換至直方圖（實驗性）");
            }

            ImGui.SameLine(0, 15);
            if (ImGuiComponents.IconButton("Clear All Button", FontAwesomeIcon.Trash))
                ImGui.OpenPopup("death_recap_clearall");

            if (ImGui.IsItemHovered()) {
                ImGui.SetTooltip("清除所有事件");
            }

            if (ImGui.BeginPopup("death_recap_clearall")) {
                ImGui.TextUnformatted("確定要清除嗎？");
                if (ImGui.Button("是")) {
                    plugin.DeathsPerPlayer.Clear();
                    ImGui.CloseCurrentPopup();
                }

                ImGui.SameLine();
                if (ImGui.Button("否")) {
                    ImGui.CloseCurrentPopup();
                }

                ImGui.EndPopup();
            }

#if DEBUG
            ImGui.PushFont(UiBuilder.IconFont);
            ImGui.SameLine(0, 15);
            if (ImGuiComponents.IconButton("Copy To Clipboard Button", FontAwesomeIcon.Copy)) {
                ImGui.SetClipboardText(JsonConvert.SerializeObject(death));
            }

            ImGui.PopFont();
            if (ImGui.IsItemHovered()) {
                ImGui.SetTooltip("將戰鬥事件複製為 JSON");
            }
#endif

            ImGui.PushFont(UiBuilder.IconFont);
            var config = FontAwesomeIcon.Cog.ToIconString();
            var configX = ImGui.GetWindowContentRegionMax().X - ImGui.GetWindowContentRegionMin().X - ImGuiHelpers.GetButtonSize(config).X;
            ImGui.PopFont();

            if (GetAutoCloseLabel() is { } autoCloseLabel) {
                var labelWidth = ImGui.CalcTextSize(autoCloseLabel).X;
                ImGui.SameLine(Math.Max(0f, configX - labelWidth - UiScale.Px(15)));
                ImGui.AlignTextToFramePadding();
                ImGui.PushStyleColor(ImGuiCol.Text, ColorAutoClose);
                ImGui.TextUnformatted(autoCloseLabel);
                ImGui.PopStyleColor();
                if (ImGui.IsItemHovered()) {
                    ImGui.SetTooltip("這個視窗是死亡時自動顯示的，倒數結束後會自動關閉。\n在視窗上點一下滑鼠即可取消自動關閉。");
                }
            }

            ImGui.PushFont(UiBuilder.IconFont);
            ImGui.SameLine(configX);
            if (ImGui.Button(config))
                plugin.ConfigWindow.IsOpen = true;

            ImGui.PopFont();
            if (ImGui.IsItemHovered()) {
                ImGui.SetTooltip("設定");
            }

            ImGui.Separator();

            if (plugin.CombatEventCapture.MissingNotice is { } missingNotice)
                ImGui.TextColored(new Vector4(1f, 0.75f, 0.3f, 1f), missingNotice);

            ImGui.Columns(2);
            ImGui.SetColumnWidth(0, UiScale.Px(160));
            ImGui.TextUnformatted("死亡記錄");
            ImGui.Spacing();
            for (var index = deaths.Count - 1; index >= 0; index--) {
                ImGui.PushID(index);
                if (ImGui.Selectable(deaths[index].Title, index == deaths.Count - 1 - SelectedDeath))
                    SelectedDeath = deaths.Count - 1 - index;
                ImGui.PopID();
            }

            ImGui.NextColumn();

            if (plugin.Configuration.ShowCombatHistogram)
                DrawCombatHistogram(death);
            else
                DrawCombatEventTable(death);
        } catch (Exception e) {
            // 每幀都會重畫：同一個例外只記一次，換成別的例外才再記，免得洗版 log。
            var signature = e.ToString();
            if (signature != lastDrawError) {
                lastDrawError = signature;
                Service.PluginLog.Error(e, "Failed to draw window");
            }
        }
    }

    public override void OnClose() {
        autoCloseAt = 0;

        if (plugin.Configuration.ShowTip && !hasShownTip) {
            Service.ChatGui.Print("[DeathRecap] 提示：可使用 /dr 或 /deathrecap 重新開啟此視窗。");
            hasShownTip = true;
        }
    }

    private void DrawPlayerSelection(string? selectedPlayerName) {
        void DrawItem(IEnumerable<Death> pdeaths, ulong id) {
            if (pdeaths.FirstOrDefault()?.PlayerName is not { } name)
                return;
            // 清單在下拉視窗的根層：以玩家 ID 區分，空名字或同名玩家都不會撞到同一個 ImGui ID。
            ImGui.PushID((nuint)id);
            if (ImGui.Selectable(name, id == SelectedPlayer))
                SelectedPlayer = id;
            ImGui.PopID();
        }

        ImGui.AlignTextToFramePadding();
        ImGui.TextUnformatted("玩家");
        ImGui.SameLine();
        ImGui.SetNextItemWidth(UiScale.Px(200));
        if (ImGui.BeginCombo("##deathRecapPlayer", selectedPlayerName)) {
            var processed = new HashSet<ulong>();

            if (Service.PartyList.Length > 0) {
                foreach (var pmem in Service.PartyList) {
                    var id = pmem.ObjectId;
                    if (processed.Contains(id) || !plugin.DeathsPerPlayer.TryGetValue(id, out var pdeaths))
                        continue;
                    DrawItem(pdeaths, id);
                    processed.Add(id);
                }
            } else if (Service.ObjectTable[0]?.GameObjectId is { } localPlayerId && plugin.DeathsPerPlayer.TryGetValue(localPlayerId, out var pdeaths)) {
                DrawItem(pdeaths, localPlayerId);
                processed.Add(localPlayerId);
            }

            foreach (var (id, pdeaths) in plugin.DeathsPerPlayer) {
                if (processed.Contains(id))
                    continue;
                DrawItem(pdeaths, id);
            }

            ImGui.EndCombo();
        }
    }

    private void DrawCombatEventTable(Death? death) {
        var culture = CultureInfo.CurrentCulture;
        if (!ReferenceEquals(culture, rowCacheCulture)) {
            rowCaches.Clear();
            rowCacheCulture = culture;
        }

        if (ImGui.BeginTable("deathrecap", 6,
                ImGuiTableFlags.Borders | ImGuiTableFlags.NoBordersInBody | ImGuiTableFlags.ScrollY | ImGuiTableFlags.Resizable | ImGuiTableFlags.Reorderable |
                ImGuiTableFlags.Hideable)) {
            ImGui.TableSetupColumn("時間", ImGuiTableColumnFlags.WidthFixed);
            ImGui.TableSetupColumn("數值", ImGuiTableColumnFlags.WidthFixed);
            ImGui.TableSetupColumn("技能");
            ImGui.TableSetupColumn("來源");
            ImGui.TableSetupColumn("作用前 HP");
            ImGui.TableSetupColumn("狀態效果");
            ImGui.TableHeadersRow();

            if (death != null)
                for (var i = death.Events.Count - 1; i >= 0; i--)
                    switch (death.Events[i]) {
                        case CombatEvent.HoT hot:
                            if (!plugin.Configuration.EventFilter.HasFlag(EventFilter.Healing))
                                continue;
                            ImGui.TableNextRow();

                            DrawTimeColumn(hot, death.TimeOfDeath, rowCaches.GetOrCreateValue(hot));

                            var total = hot.Amount;
                            while (i > 0 && death.Events[i - 1] is CombatEvent.HoT h) {
                                hot = h;
                                total += h.Amount;
                                i--;
                            }

                            // 合併後的那一列記在最後併進來的那筆上；合計對不上就重算。
                            var hotRow = rowCaches.GetOrCreateValue(hot);
                            if (hotRow.Amount == null || hotRow.AmountTotal != total) {
                                hotRow.Amount = $"+{total:N0}";
                                hotRow.AmountTotal = total;
                            }

                            ImGui.TableNextColumn(); // Amount
                            ImGui.AlignTextToFramePadding();
                            ImGuiHelper.TextColored(ColorHealingText, hotRow.Amount);

                            ImGui.TableNextColumn(); // Ability
                            ImGui.AlignTextToFramePadding();
                ImGui.TextUnformatted("持續恢復");

                            ImGui.TableNextColumn(); // Source

                            DrawHpColumn(hot, hotRow, total);
                            break;
                        case CombatEvent.DoT dot:
                            if (!plugin.Configuration.EventFilter.HasFlag(EventFilter.Damage))
                                continue;
                            ImGui.TableNextRow();

                            var dotRow = rowCaches.GetOrCreateValue(dot);
                            DrawTimeColumn(dot, death.TimeOfDeath, dotRow);

                            ImGui.TableNextColumn(); // Amount
                            ImGui.AlignTextToFramePadding();
                            ImGuiHelper.TextColored(ColorDamage, dotRow.Amount ??= $"-{dot.Amount:N0}");

                            ImGui.TableNextColumn(); // Ability
                            ImGui.AlignTextToFramePadding();
                ImGui.TextUnformatted("持續傷害");

                            ImGui.TableNextColumn(); // Source

                            DrawHpColumn(dot, dotRow);
                            break;
                        case CombatEvent.DamageTaken dt: {
                            if (!plugin.Configuration.EventFilter.HasFlag(EventFilter.Damage))
                                continue;
                            ImGui.TableNextRow();

                            var dtRow = rowCaches.GetOrCreateValue(dt);
                            DrawTimeColumn(dt, death.TimeOfDeath, dtRow);

                            ImGui.TableNextColumn(); // Amount
                            ImGui.AlignTextToFramePadding();
                            var text = dtRow.Amount ??= $"-{dt.Amount:N0}{(dt.Crit ? dt.DirectHit ? "!!" : "!" : "")}";
                            ImGuiHelper.TextColored(dt.DamageType == DamageType.Magic ? ColorMagicDamage : ColorPhysicalDamage, text);

                            if (ImGui.IsItemHovered()) {
                                ImGui.BeginTooltip();
                                ImGui.TextUnformatted(DamageTypeLabel(dt.DamageType));
                                if (dt.Crit)
                    ImGui.TextUnformatted("暴擊");
                                if (dt.DirectHit)
                    ImGui.TextUnformatted("直擊（+25%）");
                                if (dt.Parried)
                    ImGui.TextUnformatted("招架（-20%）");
                                if (dt.Blocked)
                    ImGui.TextUnformatted("格擋（-15%）");
                                ImGui.EndTooltip();
                            }

                            ImGui.TableNextColumn(); // Ability
                            if (dt.DisplayType != ActionType.None) {
                                if (GetIconImage(dt.Icon) is { } img)
                                    InlineIcon(img);

                                ImGui.AlignTextToFramePadding();
                                ImGuiHelper.TextColored(ColorAction, $"{dt.Action}");
                            }

                            ImGui.TableNextColumn(); // Source
                            ImGui.AlignTextToFramePadding();
                            ImGui.TextUnformatted(dt.Source ?? "");

                            DrawHpColumn(dt, dtRow);

                            DrawStatusEffectsColumn(dt, dtRow);
                            break;
                        }
                        case CombatEvent.Healed h: {
                            if (!plugin.Configuration.EventFilter.HasFlag(EventFilter.Healing))
                                continue;
                            ImGui.TableNextRow();

                            var hRow = rowCaches.GetOrCreateValue(h);
                            DrawTimeColumn(h, death.TimeOfDeath, hRow);

                            ImGui.TableNextColumn(); // Amount
                            ImGui.AlignTextToFramePadding();
                            ImGuiHelper.TextColored(ColorHealingText, hRow.Amount ??= $"+{h.Amount:N0}{(h.Crit ? "!" : "")}");

                            ImGui.TableNextColumn(); // Ability
                            if (GetIconImage(h.Icon) is { } img)
                                InlineIcon(img);

                            ImGui.AlignTextToFramePadding();
                            ImGuiHelper.TextColored(ColorAction, h.Action);

                            ImGui.TableNextColumn(); // Source
                            ImGui.AlignTextToFramePadding();
                            ImGui.TextUnformatted(h.Source ?? "");

                            DrawHpColumn(h, hRow);

                            DrawStatusEffectsColumn(h, hRow);
                            break;
                        }
                        case CombatEvent.StatusEffect s: {
                            switch (s.Category) {
                                case StatusCategory.Beneficial when !plugin.Configuration.EventFilter.HasFlag(EventFilter.Buffs):
                                case StatusCategory.Detrimental when !plugin.Configuration.EventFilter.HasFlag(EventFilter.Debuffs):
                                    continue;
                            }

                            ImGui.TableNextRow();

                            var sRow = rowCaches.GetOrCreateValue(s);
                            DrawTimeColumn(s, death.TimeOfDeath, sRow);

                            ImGui.TableNextColumn(); // Amount
                            ImGui.AlignTextToFramePadding();
                            ImGui.TextUnformatted(sRow.Amount ??= $"{s.Duration:N0} 秒");

                            ImGui.TableNextColumn(); // Ability
                            if (GetIconImage(s.Icon, s.StackCount) is { } img)
                                InlineIcon(img);

                            ImGui.AlignTextToFramePadding();
                            ImGui.TextUnformatted(s.Status ?? "");
                            if (ImGui.IsItemHovered()) {
                                ImGui.BeginTooltip();
                                ImGui.TextUnformatted(s.Description);
                                ImGui.EndTooltip();
                            }

                            ImGui.TableNextColumn(); // Source
                            ImGui.AlignTextToFramePadding();
                            ImGui.TextUnformatted(s.Source ?? "");

                            DrawHpColumn(s, sRow);

                            DrawStatusEffectsColumn(s, sRow);
                            break;
                        }
                    }

            ImGui.EndTable();
        }
    }

    private void DrawCombatHistogram(Death? death) {
        var style = ImGui.GetStyle();
        ImGui.Dummy(ImGui.GetWindowSize() - ImGui.GetCursorPos() - style.FramePadding * 4);
        var bbMin = ImGui.GetItemRectMin();
        var frameSize = ImGui.GetItemRectSize();
        var hovered = ImGui.IsItemHovered();

        RenderFrame(bbMin, bbMin + frameSize, ImGui.GetColorU32(ImGuiCol.FrameBg), true, style.FrameRounding);

        if (death == null || death.Events.Count == 0)
            return;

        int Next(int i) {
            for (i += 1; i < death.Events.Count && death.Events[i] is CombatEvent.StatusEffect; i++) {
            }

            return i;
        }

        var mousePos = ImGui.GetMousePos();
        var innerPos = bbMin + style.FramePadding;
        var innerSize = frameSize - style.FramePadding * 2;
        var drawList = ImGui.GetWindowDrawList();
        var n = Next(-1);
        // 全是狀態事件就沒有可畫的 HP 變化；Next 找不到下一筆時回傳 Count，取值前要先判。
        if (n >= death.Events.Count)
            return;
        if ((death.TimeOfDeath - death.Events[n].Snapshot.Time).TotalSeconds > 20)
            for (; Next(n) < death.Events.Count && (death.TimeOfDeath - death.Events[Next(n)].Snapshot.Time).TotalSeconds > 20; n = Next(n)) {
            }

        var eCur = death.Events[n];
        var yScaleMax = (uint)(eCur.Snapshot.MaxHp * 1.3);
        var tScaleMin = death.TimeOfDeath - TimeSpan.FromSeconds(20);
        var tScaleMax = death.TimeOfDeath;
        var invYScale = 1.0f / yScaleMax;
        var invTScale = 1.0f / (tScaleMax - tScaleMin).TotalSeconds;
        var pntCur = new Vector2(0, 1.0f - Math.Clamp(eCur.Snapshot.CurrentHp * invYScale, 0, 1));
        var minWidth = 5 / innerSize.X;
        var lastBarPos = float.MaxValue;

        ImGui.PushClipRect(bbMin, bbMin + frameSize, true);
        for (; n < death.Events.Count; n = Next(n)) {
            CombatEvent? eNext;
            Vector2 pntNext;
            if (n < death.Events.Count - 1) {
                eNext = death.Events[Math.Min(Next(n), death.Events.Count - 1)];
                pntNext = new Vector2((float)((eNext.Snapshot.Time - tScaleMin).TotalSeconds * invTScale),
                    1.0f - Math.Clamp(eNext.Snapshot.CurrentHp * invYScale, 0, 1));
                if (pntNext.X - pntCur.X < minWidth)
                    pntNext.X = pntCur.X + minWidth;
            } else {
                eNext = null;
                pntNext = new Vector2(1, 1);
            }

            var change = 0L;
            var text = "";
            var numCol = 0xFFu;

            switch (eCur) {
                case CombatEvent.Healed h:
                    change = h.Amount;
                    pntCur.Y -= change * invYScale;
                    text = h.Action;
                    numCol = ColorHealingText;
                    break;
                case CombatEvent.HoT hot:
                    change = hot.Amount;
                    pntCur.Y -= change * invYScale;
                    text = "持續恢復";
                    numCol = ColorHealingText;
                    break;
                case CombatEvent.DamageTaken dt:
                    change = -dt.Amount;
                    text = dt.Action;
                    numCol = dt.DamageType == DamageType.Magic ? ColorMagicDamage : ColorPhysicalDamage;
                    break;
                case CombatEvent.DoT dot:
                    change = -dot.Amount;
                    text = "持續傷害";
                    numCol = ColorDamage;
                    break;
            }

            var changeScaled = (float)change / yScaleMax;

            var pos1 = innerPos + innerSize * pntCur;
            var pos2 = innerPos + innerSize * pntNext with { Y = 1 };
            if (hovered && mousePos.X >= pos1.X && mousePos.X <= pos2.X) {
                ImGui.BeginTooltip();
                switch (eCur) {
                    case CombatEvent.Healed h: {
                        ImGui.AlignTextToFramePadding();
                ImGui.TextUnformatted("恢復");
                        ImGui.SameLine(0, 4);
                        ImGuiHelper.TextColored(numCol, $"{h.Amount:N0}");
                        ImGui.SameLine(0, 4);
                ImGui.TextUnformatted("，技能");
                        ImGui.SameLine(0, 6);
                        if (GetIconImage(h.Icon) is { } img) {
                            InlineIcon(img);
                        }

                        ImGuiHelper.TextColored(ColorAction, $"{h.Action}");
                        ImGui.SameLine(0, 4);
                ImGui.TextUnformatted($"，來源：{h.Source ?? ""}。");
                        break;
                    }
                    case CombatEvent.DamageTaken dt: {
                        ImGui.AlignTextToFramePadding();
                ImGui.TextUnformatted("受到");
                        ImGui.SameLine(0, 4);
                        ImGuiHelper.TextColored(numCol, $"{dt.Amount:N0}");
                        ImGui.SameLine(0, 4);
                ImGui.TextUnformatted("點傷害，技能");
                        ImGui.SameLine(0, 6);
                        if (GetIconImage(dt.Icon) is { } img) {
                            InlineIcon(img);
                        }

                        ImGuiHelper.TextColored(ColorAction, $"{dt.Action}");
                        ImGui.SameLine(0, 4);
                ImGui.TextUnformatted($"，來源：{dt.Source ?? ""}。");

                        break;
                    }
                    case CombatEvent.DoT dt:
                ImGui.TextUnformatted("受到");
                        ImGui.SameLine(0, 4);
                        ImGuiHelper.TextColored(numCol, $"{dt.Amount:N0}");
                        ImGui.SameLine(0, 4);
                ImGui.TextUnformatted("點持續傷害。");
                        break;
                    case CombatEvent.HoT hot:
                ImGui.TextUnformatted("透過持續恢復效果恢復");
                        ImGui.SameLine(0, 4);
                        ImGuiHelper.TextColored(numCol, $"{hot.Amount:N0}");
                        ImGui.SameLine(0, 4);
                ImGui.TextUnformatted("點 HP。");
                        break;
                }

                ImGui.TextUnformatted(
                    $"HP: {eCur.Snapshot.CurrentHp:N0} ({(float)eCur.Snapshot.CurrentHp / eCur.Snapshot.MaxHp:P1}) → {eCur.Snapshot.CurrentHp + change:N0} ({(float)(eCur.Snapshot.CurrentHp + change) / eCur.Snapshot.MaxHp:P1})");

                if (eCur.Snapshot.StatusEffects is { Count: > 0 } statusEffects) {
            ImGui.TextUnformatted("狀態效果");
                    var printSeparator = false;
                    var statusSheet = Service.DataManager.GetExcelSheet<Status>();
                    foreach (var category in statusEffects.Select(s => (Status: statusSheet.GetRow(s.Id), s.StackCount))
                                 .Reverse()
                                 .GroupBy(s => s.Status.StatusCategory)
                                 .OrderByDescending(s => s.Key)) {
                        if (category.Key == 0)
                            continue;
                        if (printSeparator) {
                            ImGuiHelper.TextColored(ColorGrey, "|");
                            ImGui.SameLine(0, 4);
                        } else
                            printSeparator = true;

                        foreach (var s in category) {
                            if (GetIconImage(s.Status.Icon, s.StackCount) is { } img) {
                                InlineIcon(img, 2);
                            }
                        }
                    }
                }

                ImGui.EndTooltip();
            }

            drawList.AddRectFilled(pos1, pos2, ColorHp);
            if (change > 0) {
                drawList.AddRectFilled(pos1, innerPos + innerSize * pntNext with { Y = pntCur.Y + changeScaled }, ColorOverlayHealed);
            } else if (change < 0) {
                drawList.AddRectFilled(pos1, innerPos + innerSize * pntNext with { Y = pntCur.Y - changeScaled }, ColorOverlayDamageTaken);
            }

            drawList.AddLine(pos1, new Vector2(pos1.X, pos2.Y), 0xA0000000, 1f);
            drawList.AddLine(pos1, new Vector2(pos2.X, pos1.Y), 0xA0000000, 1f);
            if (lastBarPos < pos1.Y)
                drawList.AddLine(pos1 with { Y = lastBarPos }, pos1, 0xA0000000, 1f);
            lastBarPos = pos1.Y;

            if (pos2.X - pos1.X > 50) {
                var textSize = ImGui.CalcTextSize(text, false, pos2.X - pos1.X);
                if (innerPos.Y + innerSize.Y - pos1.Y - innerSize.Y * Math.Abs(changeScaled) < textSize.Y) {
                    drawList.AddTextOutlined(pos1 + new Vector2(pos2.X - pos1.X - textSize.X, -textSize.Y * 2 - 10) * 0.5f, 0xFFFFFFFF, 0xFF000000, text,
                        textSize.X);
                } else {
                    drawList.AddTextOutlined(pos1 + (pos2 - pos1 - textSize + innerSize * new Vector2(0, Math.Abs(changeScaled))) * 0.5f, 0xFFFFFFFF,
                        0xFF000000, text, textSize.X);
                }

                var changeText = $"{(change > 0 ? "+" : "")}{change:N0}";
                textSize = ImGui.CalcTextSize(changeText);
                drawList.AddTextOutlined(pos1 + (new Vector2(pos2.X - pos1.X, innerSize.Y * Math.Abs(changeScaled)) - textSize) * 0.5f, numCol, 0xFF000000,
                    changeText);
            }

            if (eNext != null)
                eCur = eNext;
            pntCur = pntNext;
        }

        var maxHpLine = new Vector2(0, innerSize.Y * (1 - eCur.Snapshot.MaxHp * invYScale));
        drawList.AddLine(innerPos + maxHpLine, innerPos + innerSize with { Y = maxHpLine.Y }, ColorGrey);
        var maxHpText = eCur.Snapshot.MaxHp.ToString("N0");
        drawList.AddText(innerPos + maxHpLine - ImGui.CalcTextSize(maxHpText) with { X = 0 }, ColorGrey, maxHpText);

        // 刻度數＝20 的因數、不超過內寬／100；內寬不到 100 就不畫刻度（0 不可當除數）。
        var maxLabels = Math.Min((int)(innerSize.X * 0.01), 20);
        if (maxLabels > 0) {
            while (20 % maxLabels != 0)
                maxLabels--;

            var labelPos = (innerSize.X - 1) / maxLabels;
            for (var i = 0; i <= maxLabels; i++) {
                var pos = labelPos * i;
                drawList.AddLine(innerPos + new Vector2(pos, innerSize.Y - 10), innerPos + innerSize with { X = pos }, ColorDarkGrey, 2);
                var text = $"-{20 - 20 / maxLabels * i}";
                var textSize = ImGui.CalcTextSize(text);
                if (i == maxLabels) {
                    pos -= textSize.X + 2;
                } else if (i > 0) {
                    pos -= textSize.X * 0.5f;
                } else {
                    pos += 2;
                }

                drawList.AddText(innerPos + new Vector2(pos, innerSize.Y - textSize.Y - 10), ColorDarkGrey, text);
            }
        }

        ImGui.PopClipRect();
    }

    private static string DamageTypeLabel(DamageType type) =>
        type switch {
            DamageType.Slashing => "斬擊傷害",
            DamageType.Piercing => "突刺傷害",
            DamageType.Blunt => "打擊傷害",
            DamageType.Shot => "射擊傷害",
            DamageType.Magic => "魔法傷害",
            DamageType.Breath => "吐息傷害",
            DamageType.Physical => "物理傷害",
            DamageType.LimitBreak => "極限爆發傷害",
            _ => "未知類型傷害"
        };

    private static void RenderFrame(Vector2 pMin, Vector2 pMax, uint fillCol, bool border, float rounding) {
        var drawList = ImGui.GetWindowDrawList();
        var style = ImGui.GetStyle();
        drawList.AddRectFilled(pMin, pMax, fillCol, rounding);
        float borderSize = style.FrameBorderSize;
        if (border && borderSize > 0.0f) {
            drawList.AddRect(pMin + new Vector2(1, 1), pMax + new Vector2(1, 1), ImGui.GetColorU32(ImGuiCol.BorderShadow), rounding, 0, borderSize);
            drawList.AddRect(pMin, pMax, ImGui.GetColorU32(ImGuiCol.Border), rounding, 0, borderSize);
        }
    }

    private static void InlineIcon(IDalamudTextureWrap img, float paddingTop = 4, float paddingRight = 4) {
        var imgPos = ImGui.GetCursorScreenPos() + new Vector2(0, paddingTop);
        // ReSharper disable once PossibleLossOfFraction
        var imgSize = UiScale.Px(16 * img.Width / img.Height, 16);
        ImGui.Dummy(imgSize);
        ImGui.GetWindowDrawList().AddImage(img.Handle, imgPos, imgPos + imgSize);
        ImGui.SameLine(0, paddingRight);
    }

    private void DrawStatusEffectsColumn(CombatEvent e, RowCache row) {
        if (e.Snapshot.StatusEffects is { } statusEffects) {
            ImGui.TableNextColumn();
            foreach (var cell in row.Statuses ??= BuildStatusCells(statusEffects)) {
                if (cell.Separator) {
                    ImGui.AlignTextToFramePadding();
                    ImGuiHelper.TextColored(ColorGrey, "|");
                    ImGui.SameLine(0, 4);
                    continue;
                }

                // 貼圖每幀重新向 Dalamud 要（會晚載入、會被卸載），留著的只有圖示編號。
                if (GetIconImage(cell.Icon, cell.Stack) is { } img) {
                    InlineIcon(img);
                    if (ImGui.IsItemHovered()) {
                        ImGui.BeginTooltip();
                        ImGui.TextUnformatted(cell.Status.Name.ExtractText());
                        ImGui.TextUnformatted(cell.Status.Description.ExtractText());
                        ImGui.EndTooltip();
                    }
                }
            }
        }
    }

    // 狀態欄由左到右要畫的東西：分類大的在前、同一類裡後上的在前、無分類的整組不畫、部隊增益不畫。
    private static StatusCell[] BuildStatusCells(List<CombatEvent.StatusEffectSnapshot> statusEffects) {
        var cells = new List<StatusCell>(statusEffects.Count + 2);
        var printSeparator = false;
        var sheet = Service.DataManager.GetExcelSheet<Status>();
        foreach (var group in statusEffects.Select(s => (Status: sheet.GetRow(s.Id), s.StackCount))
                     .Reverse()
                     .GroupBy(s => s.Status.StatusCategory)
                     .OrderByDescending(s => s.Key)) {
            if (group.Key == 0)
                continue;
            if (printSeparator)
                cells.Add(new StatusCell(true, 0, 0, default));
            else
                printSeparator = true;

            foreach (var s in group) {
                if (s.Status.IsFcBuff)
                    continue;
                cells.Add(new StatusCell(false, s.Status.Icon, s.StackCount <= s.Status.MaxStacks ? s.StackCount : 0, s.Status));
            }
        }

        return cells.ToArray();
    }

    private void DrawHpColumn(CombatEvent e, RowCache row, uint hot = 0) {
        ImGui.TableNextColumn();
        ImGui.PushStyleColor(ImGuiCol.PlotHistogram, ColorHp);
        var hpFract = (float)e.Snapshot.CurrentHp / e.Snapshot.MaxHp;
        var change = hot > 0 ? (float)hot / e.Snapshot.MaxHp : 0;
        var overkill = 0;

        switch (e) {
            case CombatEvent.Healed h: change = (float)h.Amount / e.Snapshot.MaxHp; break;
            case CombatEvent.DamageTaken dt:
                overkill = (int)(dt.Amount - e.Snapshot.CurrentHp);
                change = -((float)dt.Amount / e.Snapshot.MaxHp);
                break;
            case CombatEvent.DoT dot:
                overkill = (int)(dot.Amount - e.Snapshot.CurrentHp);
                change = -((float)dot.Amount / e.Snapshot.MaxHp);
                break;
        }

        if (change > 0)
            hpFract += change;

        var text = row.Hp ??= $"{e.Snapshot.CurrentHp:N0}";
        ImGui.ProgressBar(hpFract, new Vector2(-1, 0), text);
        ImGui.PopStyleColor();

        var bbMin = ImGui.GetItemRectMin();
        var bbMax = ImGui.GetItemRectMax();

        var style = ImGui.GetStyle();
        var drawList = ImGui.GetWindowDrawList();
        if (change is > 0 or < 0) {
            drawList.PushClipRect(bbMin + new Vector2((bbMax.X - bbMin.X) * (hpFract - Math.Abs(change)), 0),
                bbMin + bbMax with { X = (float)Math.Round((bbMax.X - bbMin.X) * hpFract) }, true);
            drawList.AddRectFilled(bbMin, bbMax, change > 0 ? ColorOverlayHealed : ColorOverlayDamageTaken, style.FrameRounding);
            drawList.PopClipRect();
        }

        if (e.Snapshot.BarrierPercent > 0) {
            var barrierFract = e.Snapshot.BarrierPercent / 100f;
            drawList.PushClipRect(bbMin + new Vector2(0, (bbMax.Y - bbMin.Y) * 0.8f), bbMin + bbMax with { X = (bbMax.X - bbMin.X) * barrierFract }, true);
            drawList.AddRectFilled(bbMin, bbMax, ColorBarrier, style.FrameRounding);
            drawList.PopClipRect();
        }

        var textSiye = ImGui.CalcTextSize(text);
        drawList.AddText(new Vector2(
            Math.Clamp(bbMin.X + (bbMax.X - bbMin.X) * hpFract + style.ItemSpacing.X, bbMin.X, bbMax.X - textSiye.X - style.ItemInnerSpacing.X),
            bbMin.Y + (bbMax.Y - bbMin.Y - textSiye.Y) * 0.5f), 0xFFFFFFFF, text);

        if (overkill > 0 && ImGui.IsItemHovered()) {
            ImGui.SetTooltip($"過量傷害：{overkill:N0}");
        }
    }

    private void DrawTimeColumn(CombatEvent e, DateTime deathTime, RowCache row) {
        ImGui.TableNextColumn();
        ImGui.AlignTextToFramePadding();
        if (row.Time == null || row.TimeDeath != deathTime) {
            row.Time = $"{(e.Snapshot.Time - deathTime).TotalSeconds:N1}s";
            row.TimeDeath = deathTime;
        }

        ImGuiHelper.TextColored(ColorGrey, row.Time);
    }

    private static IDalamudTextureWrap? GetIconImage(uint? icon, uint stackCount = 0) {
        if (icon is not { } idx)
            return null;
        if (stackCount > 1)
            idx += stackCount - 1;
        // 與「TryGetIconPath 再 GetFromGame」拿到同一個共用貼圖；路徑由 Dalamud 記著，不必每次重組再查檔案在不在。
        return Service.TextureProvider.TryGetFromGameIcon(idx, out var texture)
            ? texture.GetWrapOrDefault()
            : null;
    }
}
