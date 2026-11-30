using System.Globalization;

namespace GameServer.LoadClient;

internal enum WorkloadMode { LobbyIdle, GameplayIdle, GameplayActive, CombatActive, RepeatedRound }

internal sealed record LoadOptions(
    string Server = "127.0.0.1",
    int Clients = 8,
    WorkloadMode Mode = WorkloadMode.LobbyIdle,
    int MovementHz = 20,
    int Seconds = 10,
    int WarmupSeconds = 0,
    bool BurstSetup = false,
    string Teardown = "together")
{
    internal const int MaxMovementHz = 50; // Unity's 0.02 s fixed timestep.
    internal const int MaxSeconds = 905;
    internal const int MaxMovementSteps = 30_000; // Preserves the movement path's original drift bound.

    internal const string Usage = """
        GameServer.LoadClient [--server <IPv4 hoặc hostname>] [--clients <1-2048>]
           [--mode lobby-idle|gameplay-idle|gameplay-active|combat-active|repeated-round] [--movement-hz <1-50>] [--seconds <1-905>]
           [--warmup-seconds <0-904>] [--setup serial|burst] [--teardown together|single|leave]
        Mặc định: 127.0.0.1, 8 client, lobby-idle, 20 Hz, đo 10 giây, warm-up 0 giây.
        Tổng thời gian warm-up và đo tối đa 905 giây. Gameplay-active giới hạn 30.000 bước mỗi client.
        Chế độ gameplay cần ít nhất 2 client. Phòng được chia đều, tối đa 4 client/phòng.
        """;

    internal static LoadOptions Parse(string[] args)
    {
        var options = new LoadOptions();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        for (int i = 0; i < args.Length; i += 2)
        {
            string option = args[i];
            if (i + 1 == args.Length || !seen.Add(option))
                throw new ArgumentException($"Thiếu giá trị hoặc lặp đối số {option}.");
            string value = args[i + 1];
            options = option switch
            {
                "--server" when !string.IsNullOrWhiteSpace(value) && !value.StartsWith("--") =>
                    options with { Server = value },
                "--setup" when value is "burst" or "serial" => options with { BurstSetup = value == "burst" },
                "--teardown" when value is "together" or "single" or "leave" => options with { Teardown = value },
                "--clients" => options with { Clients = ParseInt(option, value, 2048) },
                "--movement-hz" => options with { MovementHz = ParseInt(option, value, MaxMovementHz) },
                "--seconds" => options with { Seconds = ParseInt(option, value, MaxSeconds) },
                "--warmup-seconds" => options with { WarmupSeconds = ParseInt(option, value, MaxSeconds - 1, minimum: 0) },
                "--mode" => options with
                {
                    Mode = value switch
                    {
                        "lobby-idle" => WorkloadMode.LobbyIdle,
                        "gameplay-idle" => WorkloadMode.GameplayIdle,
                        "gameplay-active" => WorkloadMode.GameplayActive,
                        "combat-active" => WorkloadMode.CombatActive,
                        "repeated-round" => WorkloadMode.RepeatedRound,
                        _ => throw new ArgumentException($"Workload không hợp lệ: {value}.")
                    }
                },
                _ => throw new ArgumentException($"Đối số hoặc giá trị không hợp lệ: {option}.")
            };
        }
        if (options.Mode != WorkloadMode.LobbyIdle && options.Clients < 2)
            throw new ArgumentException("Chế độ gameplay cần ít nhất 2 client.");
        if (options.Mode == WorkloadMode.RepeatedRound && options.Clients != 2)
            throw new ArgumentException("RepeatedRound cần đúng hai client trong cùng phòng.");
        if (options.WarmupSeconds + options.Seconds > MaxSeconds)
            throw new ArgumentException($"Tổng thời gian warm-up và đo tối đa {MaxSeconds} giây.");
        if (options.Mode == WorkloadMode.GameplayActive &&
            (options.WarmupSeconds + options.Seconds) * options.MovementHz > MaxMovementSteps)
            throw new ArgumentException($"Gameplay-active cần tối đa {MaxMovementSteps} bước mỗi client trong cả lượt.");
        if (options.Mode == WorkloadMode.LobbyIdle && (options.BurstSetup || options.Teardown != "together"))
            throw new ArgumentException("Room setup and leave require a gameplay mode.");
        return options;
    }

    private static int ParseInt(string option, string value, int maximum, int minimum = 1)
    {
        if (!int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out int parsed) ||
            parsed < minimum || parsed > maximum)
            throw new ArgumentException($"{option} cần số nguyên từ {minimum} đến {maximum}.");
        return parsed;
    }
}
