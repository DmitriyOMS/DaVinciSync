using System.IO;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using DaVinciSync.Core;
using DaVinciSync.Core.Cloud;

namespace DaVinciSync.App.Services;

/// <summary>Данные приложения, зарегистрированного в облаке (ClientID и секрет).</summary>
public sealed class CloudAppConfig
{
    public string ClientId { get; set; } = "";
    public string ClientSecret { get; set; } = "";
}

public sealed class CloudAccount
{
    public string Provider { get; set; } = "yandex";
    public string Login { get; set; } = "";
    public string DisplayName { get; set; } = "";
    public string AccessToken { get; set; } = "";
    public string RefreshToken { get; set; } = "";
    public double ExpiresAt { get; set; }
}

/// <summary>
/// Подключённые облачные аккаунты. Токены и данные приложения хранятся в одном
/// файле, зашифрованном средствами Windows (DPAPI) и привязанном к учётной записи
/// пользователя: на другом компьютере или под другим пользователем он не читается.
/// </summary>
public static class CloudAccounts
{
    sealed class Vault
    {
        public CloudAppConfig? Yandex { get; set; }
        public List<CloudAccount> Accounts { get; set; } = new();
    }

    static readonly byte[] Entropy = Encoding.UTF8.GetBytes("DaVinciSync.cloud.v1");
    static readonly object Lock = new();
    static Vault? _vault;

    static string FilePath => Path.Combine(App.DataDir, "cloud.dat");

    /// <summary>Общий HTTP-клиент: без общего тайм-аута, большие загрузки идут долго.</summary>
    public static readonly HttpClient Http = new(new SocketsHttpHandler
    {
        PooledConnectionLifetime = TimeSpan.FromMinutes(5),
        ConnectTimeout = TimeSpan.FromSeconds(30),
    }) { Timeout = Timeout.InfiniteTimeSpan };

    public static event Action? Changed;

    static Vault Data
    {
        get
        {
            if (_vault != null) return _vault;
            try
            {
                if (File.Exists(FilePath))
                {
                    var plain = ProtectedData.Unprotect(File.ReadAllBytes(FilePath), Entropy, DataProtectionScope.CurrentUser);
                    _vault = JsonSerializer.Deserialize<Vault>(plain);
                }
            }
            catch (Exception e) when (e is CryptographicException or JsonException or IOException)
            {
                App.Db.Log(null, "warning", "cloud_vault", "Не удалось прочитать данные облачных аккаунтов: нужен повторный вход.");
            }
            return _vault ??= new Vault();
        }
    }

    static void Save()
    {
        var plain = JsonSerializer.SerializeToUtf8Bytes(Data);
        var tmp = FilePath + ".tmp";
        File.WriteAllBytes(tmp, ProtectedData.Protect(plain, Entropy, DataProtectionScope.CurrentUser));
        File.Move(tmp, FilePath, overwrite: true);
    }

    public static CloudAppConfig? YandexApp
    {
        get { lock (Lock) return Data.Yandex is { ClientId.Length: > 0 } y ? y : null; }
        set { lock (Lock) { Data.Yandex = value; Save(); } Changed?.Invoke(); }
    }

    public static List<CloudAccount> All(string provider)
    {
        lock (Lock) return Data.Accounts.Where(a => a.Provider == provider).ToList();
    }

    public static CloudAccount? Find(string provider, string login)
    {
        lock (Lock) return Data.Accounts.FirstOrDefault(a => a.Provider == provider && a.Login == login);
    }

    public static void Upsert(CloudAccount acc)
    {
        lock (Lock)
        {
            Data.Accounts.RemoveAll(a => a.Provider == acc.Provider && a.Login == acc.Login);
            Data.Accounts.Add(acc);
            Save();
        }
        Changed?.Invoke();
    }

    public static void Remove(string provider, string login)
    {
        lock (Lock)
        {
            Data.Accounts.RemoveAll(a => a.Provider == provider && a.Login == login);
            Save();
        }
        Changed?.Invoke();
    }

    public static YandexClient Yandex(string login) => new(Http, new YandexTokens(login));

    /// <summary>Хранилище для назначения: локальная папка или облако.</summary>
    public static IDestStorage? CreateStorage(Destination d) => d.Kind switch
    {
        DestKind.Local => new LocalStorage(d.Path),
        DestKind.Yandex => new YandexStorage(Yandex(d.Account), d.Path),
        _ => null,
    };

    /// <summary>Токен аккаунта Яндекса; при ответе 401 обновляется по refresh-токену.</summary>
    sealed class YandexTokens(string login) : ITokenSource
    {
        public string Account => login;

        public Task<string?> GetAsync(CancellationToken ct) =>
            Task.FromResult(Find("yandex", login) is { AccessToken.Length: > 0 } a ? a.AccessToken : null);

        public async Task<bool> RefreshAsync(CancellationToken ct)
        {
            var acc = Find("yandex", login);
            var app = YandexApp;
            if (acc == null || app == null || acc.RefreshToken.Length == 0) return false;
            try
            {
                var fresh = await YandexAuth.RefreshAsync(app, acc, ct).ConfigureAwait(false);
                Upsert(fresh);
                return true;
            }
            catch (Exception e) when (e is HttpRequestException or CloudException or JsonException)
            {
                return false;
            }
        }
    }
}
