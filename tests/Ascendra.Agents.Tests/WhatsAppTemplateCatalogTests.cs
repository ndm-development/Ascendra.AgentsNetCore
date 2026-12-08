using Ascendra.Agents.Web.Domain;
using Ascendra.Agents.Web.Services;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;

namespace Ascendra.Agents.Tests;

public sealed class WhatsAppTemplateCatalogTests
{
    [Fact]
    public void Build_Beneficios_PrependsFirstClientName()
    {
        var message = Catalog().Build("Beneficios", Client("MARÍA FERNANDA LÓPEZ RUIZ"), string.Empty);

        Assert.StartsWith("*MARÍA*, *BANCO AZTECA*", message, StringComparison.Ordinal);
    }

    [Fact]
    public void Build_Contencion_PrependsCompleteClientName()
    {
        var message = Catalog().Build("contencion", Client("MARÍA FERNANDA LÓPEZ RUIZ"), string.Empty);

        Assert.StartsWith("*MARÍA FERNANDA LÓPEZ RUIZ*, Realice su *pago pendiente*", message, StringComparison.Ordinal);
    }

    [Fact]
    public void Build_OtherTemplate_DoesNotAddClientNamePrefix()
    {
        var message = Catalog().Build("pago", Client("MARÍA FERNANDA LÓPEZ RUIZ"), string.Empty);

        Assert.Equal("Le pido que nos ayude con el reporte de pago por este medio.", message);
    }

    private static WhatsAppTemplateCatalog Catalog() => new(
        new TestHostEnvironment(RepositoryRoot()),
        NullLogger<WhatsAppTemplateCatalog>.Instance);

    private static ContactRecord Client(string name) => new(
        "1-1-123", "5512345678", string.Empty, string.Empty, name,
        "Préstamo", 100m, "Activo", "Cartera");

    private static string RepositoryRoot() => Path.GetFullPath(Path.Combine(
        AppContext.BaseDirectory, "..", "..", "..", "..", ".."));

    private sealed class TestHostEnvironment(string contentRootPath) : IHostEnvironment
    {
        public string EnvironmentName { get; set; } = Environments.Development;
        public string ApplicationName { get; set; } = "Ascendra.Agents.Tests";
        public string ContentRootPath { get; set; } = contentRootPath;
        public IFileProvider ContentRootFileProvider { get; set; } = new NullFileProvider();
    }
}
