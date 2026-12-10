using System;
using System.Numerics;
using System.Text;
using Dalamud.Bindings.ImGui;
using Dalamud.Game.Text;
using Dalamud.Game.Text.SeStringHandling;
using Dalamud.Game.Text.SeStringHandling.Payloads;
using Dalamud.Interface.Utility;
using Dalamud.Interface.Windowing;
using DeathRecap.Events;
using DeathRecap.Game;

namespace DeathRecap.UI;

public class NotificationHandler : Window {
    private readonly DalamudLinkPayload chatLinkPayload;
    private readonly DeathRecapPlugin plugin;
    private Death? popupDeath;
    private bool windowWasMoved;
    private Vector2? initialPos;

    public NotificationHandler(DeathRecapPlugin plugin) : base("###deathRecapPopup",
        ImGuiWindowFlags.NoResize | ImGuiWindowFlags.NoCollapse | ImGuiWindowFlags.NoFocusOnAppearing) {
        this.plugin = plugin;

        PositionCondition = ImGuiCond.FirstUseEver;

        chatLinkPayload = Service.ChatGui.AddChatLinkHandler(0, OnChatLinkClick);
    }

    // 建構子不在框架執行緒：初始位置留到第一次 PreDraw（繪製執行緒、Begin 之前）才讀視窗資訊算。
    public override void PreDraw() {
        Size = UiScale.WindowSize(200, 80); // 不能拉大小：每幀依字級算，下面置中也用這個尺寸。
        if (initialPos != null)
            return;
        var viewport = ImGui.GetMainViewport();
        initialPos = viewport.WorkPos + (viewport.WorkSize - Size!.Value * ImGuiHelpers.GlobalScale) * .5f;
        Position = initialPos;
    }

    private void OnChatLinkClick(uint cmdId, SeString msg) {
        if (msg.Payloads is [.., RawPayload p, _] && DeathNotificationPayload.Decode(p) is { } payload
                                                  && plugin.DeathsPerPlayer.TryGetValue(payload.PlayerId, out var deaths)) {
            var selectedDeath = 0;
            if (deaths.FindLastIndex(d => d.TimeOfDeath.Ticks == payload.DeathTimestamp) is >= 0 and var idx) {
                selectedDeath = deaths.Count - idx - 1;
            }

            // 使用者自己點了聊天連結，這不是自動顯示：把自動關閉倒數取消掉。
            plugin.Window.CancelAutoCloseCountdown();

            if (plugin.Window.SelectedPlayer == deaths[0].PlayerId && plugin.Window.SelectedDeath == selectedDeath) {
                plugin.Window.Toggle();
            } else {
                plugin.Window.IsOpen = true;
                plugin.Window.SelectedPlayer = deaths[0].PlayerId;
                plugin.Window.SelectedDeath = selectedDeath;
            }
        }
    }

    public override void Draw() {
        windowWasMoved = initialPos is not { } pos || ImGui.GetWindowPos() != pos;

        WindowName = windowWasMoved ? "###deathRecapPopup" : "（可拖曳移動）###deathRecapPopup";

        var elapsed = (DateTime.Now - popupDeath?.TimeOfDeath)?.TotalSeconds;
        if (!plugin.Window.IsOpen && elapsed < 30) {
            var label = $"顯示死亡回顧 {30 - elapsed:N0} 秒";
            if (popupDeath?.PlayerName is { } playerName)
                label = AppendCenteredPlayerName(label, playerName);

            if (ImGui.Button(label, new Vector2(-1, -1))) {
                // 使用者自己按了彈出視窗的按鈕，這不是自動顯示：把自動關閉倒數取消掉。
                plugin.Window.CancelAutoCloseCountdown();
                plugin.Window.IsOpen = true;
                if (popupDeath?.PlayerId is { } id)
                    plugin.Window.SelectedPlayer = id;

                popupDeath = null;
                IsOpen = false;
            }
        } else {
            IsOpen = false;
        }
    }

    private static string AppendCenteredPlayerName(string label, string pname) {
        var length = ImGui.CalcTextSize(label).X;
        var spclength = ImGui.CalcTextSize(" ").X;
        var namelength = ImGui.CalcTextSize(pname).X;
        var spccount = (int)Math.Round((namelength - length) / 2f / spclength);
        if (spccount == 0)
            return label + "\n" + pname;
        if (spccount > 0) {
            var strbld = new StringBuilder(spccount * 2 + label.Length + pname.Length + 1);
            strbld.Append(' ', spccount);
            strbld.Append(label);
            strbld.Append(' ', spccount);
            strbld.Append('\n');
            strbld.Append(pname);
            return strbld.ToString();
        } else {
            var strbld = new StringBuilder(-spccount * 2 + label.Length + pname.Length + 1);
            strbld.Append(label);
            strbld.Append('\n');
            strbld.Append(' ', -spccount);
            strbld.Append(pname);
            strbld.Append(' ', -spccount);
            return strbld.ToString();
        }
    }

    public void DisplayDeath(Death death) {
        var displayType = plugin.ConditionEvaluator.GetNotificationType(death.PlayerId);
        switch (displayType) {
            case NotificationStyle.Popup:
                popupDeath = death;
                IsOpen = true;
                break;
            case NotificationStyle.Chat:
                var chatMsg = HasAuthor(plugin.Configuration.ChatType)
                    ? new SeString(chatLinkPayload, new TextPayload(" 已死亡 "), new UIForegroundPayload(710), new TextPayload("[ 顯示死亡回顧 ]"),
                        new UIForegroundPayload(0), new DeathNotificationPayload(death.TimeOfDeath.Ticks, death.PlayerId), RawPayload.LinkTerminator)
                    : new SeString(chatLinkPayload, new UIForegroundPayload(1), new TextPayload(death.PlayerName), new UIForegroundPayload(0),
                        new TextPayload(" 已死亡 "), new UIForegroundPayload(710), new TextPayload("[ 顯示死亡回顧 ]"), new UIForegroundPayload(0),
                        new DeathNotificationPayload(death.TimeOfDeath.Ticks, death.PlayerId), RawPayload.LinkTerminator);
                Service.ChatGui.Print(new XivChatEntry { Message = chatMsg, Type = plugin.Configuration.ChatType, Name = death.PlayerName });
                break;
            case NotificationStyle.OpenDeathRecap:
                // 這是唯一「死亡事件自動彈出死亡回顧」的路徑，套用自動關閉倒數。
                plugin.Window.IsOpen = true;
                plugin.Window.SelectedPlayer = death.PlayerId;
                plugin.Window.SelectedDeath = 0;
                plugin.Window.BeginAutoCloseCountdown();
                break;
        }
    }

    private static bool HasAuthor(XivChatType chatType) =>
        chatType switch {
            XivChatType.None => false,
            XivChatType.Debug => false,
            XivChatType.Urgent => false,
            XivChatType.Notice => false,
            XivChatType.StandardEmote => false,
            XivChatType.Echo => false,
            XivChatType.SystemError => false,
            XivChatType.SystemMessage => false,
            XivChatType.GatheringSystemMessage => false,
            XivChatType.ErrorMessage => false,
            XivChatType.RetainerSale => false,
            _ => true
        };
}
