// Provider-neutral interface for NOTAM sources, plus the exception providers throw.
using NoticeToSimPilots.Core.Models;
namespace NoticeToSimPilots.Core.Providers;

public interface INotamProvider
{
    string Name { get; }
    Task<IReadOnlyList<Notam>> FetchAsync(IReadOnlyList<string> icaos, CancellationToken ct);
}

public sealed class ProviderException : Exception
{
    public int? StatusCode { get; }
    public ProviderException(string message, int? statusCode = null, Exception? inner = null) : base(message, inner) { StatusCode = statusCode; }
}
