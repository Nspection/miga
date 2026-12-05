namespace MIGA_Agent.Services
{
    public sealed record AdminGrantAccess(string Host, int Port, string Installation, string Pin, string Actor)
    {
        internal AdminGrantEndpoint Endpoint => new(Host, Port, Installation, Pin);
    }
}
