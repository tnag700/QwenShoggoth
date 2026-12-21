namespace Shoggoth.Core.Slots;

/// <summary>config/server-preference.json. Отсутствующее разрешение, в том числе в старом файле, означает запрет.</summary>
public sealed class ServerPreferenceOptions
{
    private readonly object _gate = new();

    public List<string> AllowedEndpoints { get; set; } = [];
    public bool SoftGlobal { get; set; }
    public bool AllowAutoSelection { get; set; }

    /// <summary>Первый непустой список задаёт и порядок, и мягкость. Разрешение на выход в пул общее.</summary>
    public ServerSelection Resolve(IReadOnlyList<string>? node = null, bool nodeSoft = false,
        IReadOnlyList<string>? profile = null, bool profileSoft = false)
    {
        lock (_gate)
        {
            if (node is { Count: > 0 }) return new(ServerListSource.Node, [.. node], nodeSoft, AllowAutoSelection);
            if (profile is { Count: > 0 }) return new(ServerListSource.Profile, [.. profile], profileSoft, AllowAutoSelection);
            if (AllowedEndpoints is { Count: > 0 } global)
                return new(ServerListSource.Global, [.. global], SoftGlobal, AllowAutoSelection);
            return new(ServerListSource.None, null, false, AllowAutoSelection);
        }
    }

    /// <summary>Публикуем список и разрешение вместе, чтобы очистка с запретом авто не открыла пул на один ход.</summary>
    public void Apply(ServerPreferenceOptions saved)
    {
        lock (_gate)
        {
            AllowedEndpoints = [.. saved.AllowedEndpoints];
            SoftGlobal = saved.SoftGlobal;
            AllowAutoSelection = saved.AllowAutoSelection;
        }
    }

    /// <summary>Собственный список типа джобы всегда жёсткий. Пустой наследует общие настройки.</summary>
    public ServerSelection ResolveBackground(IReadOnlyList<string>? allowed) =>
        allowed is { Count: > 0 } ? new(ServerListSource.Background, [.. allowed], false, AllowAutoSelection) : Resolve();
}

public enum ServerListSource { None, Global, Profile, Node, Background }

/// <summary>Снимок выбора. Пустой список нельзя передавать в SlotManager без проверки разрешения на авто.</summary>
public sealed record ServerSelection(ServerListSource Source, IReadOnlyList<string>? Listed, bool Soft, bool AllowAutoSelection)
{
    public const string Hint = "Выберите сервер в списке или разрешите автовыбор в «Серверы → Прочее».";
    public bool Blocked => !AllowAutoSelection && Listed is not { Count: > 0 };
    public bool ExpandList => AllowAutoSelection && Soft;

    public bool Permits(string id) => Listed is { Count: > 0 }
        ? ExpandList || Listed.Contains(id)
        : AllowAutoSelection;

    public void EnsureAllowed()
    {
        if (Blocked) throw new InvalidOperationException(Hint);
    }
}
