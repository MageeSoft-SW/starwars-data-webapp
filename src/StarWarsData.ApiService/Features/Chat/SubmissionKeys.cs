using Microsoft.AspNetCore.DataProtection;

namespace StarWarsData.ApiService.Features.Chat;

public static class SubmissionKeys
{
    public static void Configure(IServiceCollection services, bool production, bool enabled, string? directory)
    {
        Validate(production, enabled, directory);
        var protection = services.AddDataProtection();
        if (!string.IsNullOrWhiteSpace(directory))
            protection.PersistKeysToFileSystem(new DirectoryInfo(directory));
    }

    static void Validate(bool production, bool enabled, string? directory)
    {
        if (!production || !enabled)
            return;

        const string message = "Production submission auditing requires DataProtection:KeyDirectory to point to an existing, writable, persistent key directory.";
        if (string.IsNullOrWhiteSpace(directory) || !Path.IsPathFullyQualified(directory) || !Directory.Exists(directory))
            throw new InvalidOperationException(message);

        try
        {
            using var probe = new FileStream(Path.Combine(directory, Path.GetRandomFileName()), FileMode.CreateNew, FileAccess.Write, FileShare.None, 1, FileOptions.DeleteOnClose);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw new InvalidOperationException(message, ex);
        }
    }
}
