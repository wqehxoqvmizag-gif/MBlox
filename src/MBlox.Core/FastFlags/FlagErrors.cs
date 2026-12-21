namespace MBlox.Core.FastFlags;

public static class FlagErrors
{
    public static bool IsExpected(Exception ex) => ex is FlagException or IOException or
        UnauthorizedAccessException or System.Security.SecurityException or System.ComponentModel.Win32Exception;

    public static string Describe(Exception ex) => ex switch
    {
        FlagException => ex.Message,
        UnauthorizedAccessException or System.Security.SecurityException => "Нет доступа к файлу. Проверьте права на папку.",
        _ => "Не удалось выполнить операцию. Проверьте свободное место и доступ к файлу."
    };
}
