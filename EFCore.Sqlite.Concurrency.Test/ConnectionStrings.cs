namespace EFCore.Sqlite.Concurrency.Test;

internal static class ConnectionStrings
{
    internal static string Unique()
    {
        var path = Path.Combine(Path.GetTempPath(), $"efsqlite_{Guid.NewGuid():N}.db");
        return $"Data Source={path}";
    }
}
