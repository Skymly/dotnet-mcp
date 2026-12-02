namespace DotNetMcp.Core;

internal static class ResolveBudgetContext
{
    internal static readonly AsyncLocal<CancellationToken?> CallerCancellation = new();
}
