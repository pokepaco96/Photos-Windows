using Microsoft.Extensions.DependencyInjection;
using PhotosWindows.Application.Abstractions;
using PhotosWindows.Application.Backup;
using PhotosWindows.Application.Import;
using PhotosWindows.Application.Library;
using PhotosWindows.Application.Organization;
using PhotosWindows.Domain;
using PhotosWindows.Imaging;
using PhotosWindows.Infrastructure;
using PhotosWindows.Infrastructure.Settings;

// One long operation in a process of its own, so that CrashTests can kill it at any moment: harness <operation> <profile> <library> <argument>
var (operation, profile, root, argument) = (args[0], args[1], args[2], args[3]);
var services = new ServiceCollection();
services.AddLogging();
services.AddPhotosWindowsCore(new DefaultAppPaths(profile));
services.AddPhotosWindowsImaging();
services.AddSingleton<IFileDeleter, DirectDeleter>();
await using var provider = services.BuildServiceProvider();
var none = CancellationToken.None;
await provider.GetRequiredService<LibraryManager>().OpenAsync(root, none);
var import = provider.GetRequiredService<ImportService>();
Console.WriteLine("READY");
switch (operation)
{
    case "import":
        var unfinished = (await provider.GetRequiredService<IImportJobRepository>().GetJobsAsync(1, none)).FirstOrDefault();
        if (unfinished is { Status: ImportJobStatus.Interrupted }) await import.ResumeAsync(unfinished.Id, null, none);
        else await import.ImportAsync(new ImportRequest([argument], ImportMode.CopyToLibrary), null, none);
        break;
    case "backup":
        await provider.GetRequiredService<BackupService>().CreateBackupAsync(argument, true, null, none);
        break;
    case "restore":
        await provider.GetRequiredService<BackupService>().RestoreCatalogInPlaceAsync(argument, none);
        break;
    case "trash":
        var assets = provider.GetRequiredService<IAssetRepository>();
        var ids = (await assets.QueryAsync(new AssetQuery { Scope = LibraryScope.RecentlyDeleted }, none)).Select(a => a.Id).ToList();
        var organization = provider.GetRequiredService<OrganizationService>();
        await organization.DeletePermanentlyAsync(await organization.PlanPermanentDeletionAsync(ids, false, none), none);
        break;
    default:
        return 2;
}

Console.WriteLine("DONE");
return 0;

/// <summary>Deletes for real: nothing of a test goes to the user's Recycle Bin.</summary>
internal sealed class DirectDeleter : IFileDeleter
{
    public bool IsRecoverable => false;

    public void Delete(string path) => File.Delete(path);
}
