using System.Text.Json.Nodes;

namespace SiberiaConnect;

/// <summary>
/// Все обращения и продолжения выполняются в UI-потоке. Ручная проверка может
/// присоединиться к таймеру: итог нужен и тогда, когда новой версии нет.
/// Только владелец запроса получает true и может запустить загрузку.
/// </summary>
internal sealed class UpdateCheck
{
    private bool _checking, _manual;

    internal async Task<bool> RunAsync(bool manual, Func<Task<(string Version, string Error)>> query,
        Action<JsonObject> emit)
    {
        if (_checking)
        {
            _manual |= manual;
            return false;
        }
        _checking = true;
        _manual = manual;
        try
        {
            var (version, error) = await query();
            if (!string.IsNullOrEmpty(version))
            {
                emit(new JsonObject { ["type"] = "update", ["stage"] = "available", ["version"] = version });
                return true;
            }
            if (_manual)
                emit(new JsonObject { ["type"] = "update", ["stage"] = error == null ? "none" : "error", ["text"] = error ?? "" });
            return false;
        }
        catch (Exception ex)
        {
            if (_manual)
                emit(Error(ex is TimeoutException or OperationCanceledException
                    ? "Сервер обновлений не ответил вовремя" : "Не удалось проверить обновления"));
            throw;
        }
        finally { _checking = _manual = false; }
    }

    internal static JsonObject Error(string text) =>
        new() { ["type"] = "update", ["stage"] = "error", ["text"] = text };
}
