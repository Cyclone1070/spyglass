namespace spyglass_backend.Configuration
{
    public record ProxySettings
    {
        public string RelayUrl { get; init; } = string.Empty;

        public bool IsConfigured => !string.IsNullOrWhiteSpace(RelayUrl);
    }
}
