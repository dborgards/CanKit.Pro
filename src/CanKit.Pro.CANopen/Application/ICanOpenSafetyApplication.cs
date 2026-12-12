namespace CanKit.Pro.CANopen.Application;

/// <summary>Optional application-level permission for producing SRDOs that map this application's
/// objects. The node checks it on its actor before every pair. False suppresses the pair so a
/// consumer reaches its safe state through the safeguard timeout. Communication CRC validation
/// remains independently required.</summary>
public interface ICanOpenSafetyApplication
{
    /// <summary>True only while the application configuration and its process values are valid.
    /// Must be non-blocking and must not modify the dictionary.</summary>
    bool IsSafetyValid { get; }
}
