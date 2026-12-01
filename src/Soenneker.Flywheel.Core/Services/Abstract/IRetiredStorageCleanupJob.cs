namespace Soenneker.Flywheel.Core.Services.Abstract;

/// <summary>A provider job that removes retired storage layouts in the configured namespace.</summary>
public interface IRetiredStorageCleanupJob : IJobInvoker { }
