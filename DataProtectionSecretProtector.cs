using Microsoft.AspNetCore.DataProtection;
using Gears.Workspaces;

namespace Gears.Server;

/// <summary>Protects secrets at rest (environment connection strings) with ASP.NET Data Protection.</summary>
internal sealed class DataProtectionSecretProtector(IDataProtectionProvider provider) : ISecretProtector
{
    private readonly IDataProtector _protector = provider.CreateProtector("Gears.Secrets.v1");

    public string Protect(string plain) => _protector.Protect(plain);

    public string Unprotect(string protectedText) => _protector.Unprotect(protectedText);
}
