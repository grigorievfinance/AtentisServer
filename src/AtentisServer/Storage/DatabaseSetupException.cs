namespace AtentisServer.Storage;

/// <summary>Проблема с настройкой базы данных, описанная простым языком (показывается пользователю в панели как есть).</summary>
public sealed class DatabaseSetupException : Exception
{
    public DatabaseSetupException(string message, Exception? inner = null) : base(message, inner) { }
}
