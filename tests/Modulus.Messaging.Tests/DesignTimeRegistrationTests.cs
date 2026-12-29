using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;
using Xunit;

namespace Modulus.Messaging.Tests;

// EF.IsDesignTime is process-wide, so no other registration test may run at the same time.
[CollectionDefinition(nameof(DesignTimeRegistrationTests), DisableParallelization = true)]
[Collection(nameof(DesignTimeRegistrationTests))]
public class DesignTimeRegistrationTests
{
    [Theory]
    [InlineData(Transport.RabbitMq)]
    [InlineData(Transport.AzureServiceBus)]
    public void Missing_connection_is_rejected_except_under_dotnet_ef(Transport transport)
    {
        void Register() => new ServiceCollection().AddModulusMessaging(options => options.Transport = transport);

        Should.Throw<InvalidOperationException>(Register);

        EF.IsDesignTime = true;
        try
        {
            Should.NotThrow(Register);
        }
        finally
        {
            EF.IsDesignTime = false;
        }
    }
}
