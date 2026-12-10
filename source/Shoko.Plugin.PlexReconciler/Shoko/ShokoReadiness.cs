namespace Shoko.Plugin.PlexReconciler.Shoko;

/// <summary>
/// Shoko's database was not ready for a read. Not a <see cref="ShokoException"/>: that one means Shoko's data is
/// unavailable and fails the run, while this one means the run should wait and try again.
/// </summary>
public sealed class ShokoNotReadyException(string message, Exception inner) : Exception(message, inner);

/// <summary>
/// Recognises Shoko's "database not ready" exception by type name, because the type is missing from the
/// Shoko.Abstractions version the plugin builds against.
/// </summary>
internal static class ShokoReadiness
{
    public const string NotReadyTypeName = "Shoko.Abstractions.Core.Exceptions.DatabaseNotReadyException";

    public static bool IsNotReady(Exception? ex)
    {
        if (ex is null)
            return false;
        if (ex is ShokoNotReadyException || ex.GetType().FullName == NotReadyTypeName)
            return true;
        if (ex is AggregateException aggregate && aggregate.InnerExceptions.Any(IsNotReady))
            return true;
        return IsNotReady(ex.InnerException);
    }
}
