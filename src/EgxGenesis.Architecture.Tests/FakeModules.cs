// Deliberate module-rule violations; the negative controls in ModuleSeamTests assert
// that the ADR-0001 rules catch exactly these.
namespace EgxGenesis.FakeModules.Records.Internal
{
    public sealed class Secret;
}

namespace EgxGenesis.FakeModules.Access
{
    internal sealed class Cheats
    {
        private readonly EgxGenesis.FakeModules.Records.Internal.Secret _secret = new();
    }
}

namespace EgxGenesis.FakeModules.Endpoints
{
    internal sealed class Cheats
    {
        private readonly Npgsql.NpgsqlConnection? _connection;
    }
}

namespace EgxGenesis.FakeModules.Rules
{
    internal sealed class Cheats
    {
        private readonly Npgsql.NpgsqlConnection? _connection;
    }
}
