using System.Globalization;
using Module.Agentrouter.Features.Claim;

namespace Module.Agentrouter.Features.Shortcuts;

/// <summary>
/// The Login cell's symbol for one profile's stored sign-in result.
///
/// <para>One rule serves both the row display and Claim all's queue, so
/// "checked" cannot mean two different things. A stored result only counts for
/// the day it was read; yesterday's result is not today's check.</para>
/// </summary>
internal static class LoginCell
{
    public const string Success = "✓";
    public const string Failure = "✗";
    public const string Unknown = "—";

    /// <summary>True when the stored result belongs to the given day.</summary>
    public static bool IsToday(LoginSnapshot? login, DateTime now)
        => login is not null
        && string.Equals(
            login.LocalDate,
            now.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
            StringComparison.Ordinal);

    /// <summary>
    /// `✓` only for a verified success today, `✗` for a verified failure today,
    /// `—` when no usable result exists for today.
    /// </summary>
    public static string Symbol(LoginSnapshot? login, DateTime now)
        => login is null || !login.Verified || !IsToday(login, now)
            ? Unknown
            : login.Success ? Success : Failure;

    /// <summary>The queue test: only the success symbol counts as checked.</summary>
    public static bool IsCheckedToday(LoginSnapshot? login, DateTime now)
        => Symbol(login, now) == Success;
}
