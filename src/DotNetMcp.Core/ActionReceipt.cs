using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.CodeAnalysis.CodeActions;

namespace DotNetMcp.Core;

internal static class ActionReceipt
{
    public static string Create(long epoch, string tool, string locator, int index, CollectedCodeAction action) =>
        Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(
            new object?[] { epoch, tool, locator, index, action.Provider, action.Action.Title, action.Action.EquivalenceKey })));
}

internal sealed record CollectedCodeAction(string Provider, CodeAction Action)
{
    internal static string ProviderId(object provider) =>
        provider.GetType().AssemblyQualifiedName ?? provider.GetType().FullName ?? provider.GetType().Name;
}