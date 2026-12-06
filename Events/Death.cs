using System;
using System.Collections.Generic;

namespace DeathRecap.Events;

public record Death {
    public uint PlayerId { get; internal init; }
    public string PlayerName { get; internal init; } = null!;
    public DateTime TimeOfDeath { get; internal init; }

    public List<CombatEvent> Events { get; internal init; } = null!;

    // 死亡清單每幀讀一次：經過秒數沒變就沿用上次的字串。
    private long titleSeconds = -1;
    private string titleText = "";

    public string Title {
        get {
            var seconds = Math.Max(0L, (long)DateTime.Now.Subtract(TimeOfDeath).TotalSeconds);
            if (seconds == titleSeconds)
                return titleText;

            titleSeconds = seconds;
            titleText = seconds switch {
                < 60 => $"{seconds} 秒前",
                < 120 => "約 1 分鐘前",
                < 3600 => $"{seconds / 60} 分鐘前",
                < 7200 => "約 1 小時前",
                _ => $"{seconds / 3600} 小時前"
            };
            return titleText;
        }
    }
}
