using System.Xml.Linq;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.DataProtection.KeyManagement;
using Microsoft.AspNetCore.DataProtection.Repositories;
using Microsoft.Extensions.DependencyInjection;

if (args.Length != 1 || !Path.IsPathFullyQualified(args[0]))
{
    Console.Error.WriteLine("Indica la ruta absoluta de un archivo nuevo en un directorio privado.");
    return 1;
}

var services = new ServiceCollection();
services.AddLogging();
services.AddDataProtection();
services.Configure<KeyManagementOptions>(options => options.XmlRepository = new SingleFileRepository(args[0]));
using var provider = services.BuildServiceProvider();
var now = DateTimeOffset.UtcNow;
provider.GetRequiredService<IKeyManager>().CreateNewKey(now, now.AddDays(90));
Console.WriteLine("Clave de Data Protection creada. No imprimas ni versiones su contenido.");
return 0;

sealed class SingleFileRepository(string output) : IXmlRepository
{
    public IReadOnlyCollection<XElement> GetAllElements() => [];

    public void StoreElement(XElement element, string friendlyName)
    {
        var options = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write, Share = FileShare.None };
        if (!OperatingSystem.IsWindows())
            options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        using var stream = new FileStream(output, options);
        element.Save(stream);
    }
}
