using Modulus.Cli.Infrastructure;
using Shouldly;
using Xunit;

namespace Modulus.Cli.Tests.Infrastructure;

public class FileSystemTests
{
    [Fact]
    public void DeleteFile_leaves_neighbouring_files_intact()
    {
        var directory = Directory.CreateTempSubdirectory();
        try
        {
            var target = Path.Combine(directory.FullName, "Shop.WebApi_orders.json");
            var neighbour = Path.Combine(directory.FullName, "Shop.WebApi_back_orders.json");
            File.WriteAllText(target, "{}");
            File.WriteAllText(neighbour, "{}");

            new FileSystem().DeleteFile(target);

            File.Exists(target).ShouldBeFalse();
            File.Exists(neighbour).ShouldBeTrue();
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }
}
