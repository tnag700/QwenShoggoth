namespace Shoggoth.Core.Specifications;

public interface ISpecificationStore
{
    byte[]? Read(bool backup = false);
    void EnsureDirectory();
    IPreparedSpecification Prepare(byte[] data, string? expectedHash);
    bool Matches(string? expectedHash);
}

public interface IPreparedSpecification : IDisposable
{
    void Commit();
}
