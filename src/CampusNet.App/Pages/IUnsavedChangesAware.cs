namespace CampusNet.App.Pages;

public interface IUnsavedChangesAware
{
    bool HasUnsavedChanges { get; }
    Task<bool> ConfirmLeaveAsync();
}
