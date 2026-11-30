namespace DaVinciSync.Core.Cloud;

public enum CloudError { Network, Auth, NoSpace, NotFound, Conflict, TooBig, Server, HashPending }

/// <summary>Ошибка облака. Наследует IOException, поэтому движок обрабатывает её
/// как ошибку назначения: копирование туда прекращается, остальные продолжаются.</summary>
public sealed class CloudException(CloudError kind, string message, int status = 0) : IOException(message)
{
    public CloudError Kind { get; } = kind;
    public int Status { get; } = status;
}

/// <summary>Отдельный файл нельзя записать (например, больше допустимого размера):
/// файл пропускается с отметкой в журнале, остальные копируются.</summary>
public sealed class SkipFileException(string message) : Exception(message) { }

/// <summary>Источник токена доступа к аккаунту облака.</summary>
public interface ITokenSource
{
    string Account { get; }
    /// <summary>Текущий токен; null — входа нет.</summary>
    Task<string?> GetAsync(CancellationToken ct);
    /// <summary>Обновляет токен после ответа 401. False — нужен повторный вход.</summary>
    Task<bool> RefreshAsync(CancellationToken ct);
}

/// <summary>Неизменный токен — для тестов и разовых проверок.</summary>
public sealed class StaticToken(string account, string? token) : ITokenSource
{
    public string Account { get; } = account;
    public Task<string?> GetAsync(CancellationToken ct) => Task.FromResult(token);
    public Task<bool> RefreshAsync(CancellationToken ct) => Task.FromResult(false);
}
