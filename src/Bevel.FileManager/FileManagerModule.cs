using Bevel.Core;
using Bevel.Core.Vfs;
using Bevel.FileManager.FileOperations;
using Microsoft.Extensions.DependencyInjection;

namespace Bevel.FileManager;

/// <summary>Self-registers the file manager module's services.</summary>
public sealed class FileManagerModule : IModule
{
    public string Name => "FileManager";

    public void ConfigureServices(IServiceCollection services)
    {
        // VFS root + providers
        services.AddSingleton<VfsRoot>(sp =>
        {
            var root = new VfsRoot();
            // The system's own trash where the platform has one (Windows, Linux); ~/.Trash otherwise.
            var trash = sp.GetService<Bevel.Pal.Abstractions.ITrashStore>();
            root.Register(new LocalFsProvider(trashStore: trash));
            // Volume labels come from the active PAL when it provides them (bevel-1cc);
            // GetService (not Required) because the Fake PAL registers none.
            root.Register(new ComputerProvider(sp.GetService<Bevel.Pal.Abstractions.IVolumeLabelSource>()));
            // Makes the Trash tree node browsable (bevel-sw3k) — before this, selecting it threw
            // KeyNotFoundException (swallowed) because no "trash" provider was registered.
            root.Register(new TrashProvider(store: trash));
            // bevel-lkib: makes the Network tree node browsable the same way — lists mounted network
            // volumes instead of dying on an unregistered "net" scheme.
            root.Register(new NetworkProvider());
            return root;
        });

        // Settings: the ISettingsService is now registered role-aware in CompositionRoot
        // (core-owns-settings, bevel-6nve) — the real DB-backed SettingsService for Core/All, a
        // RemoteSettingsService peer for Taskbar/Filer/Desktop — so this module no longer binds it.
        services.AddTransient<SettingsWindow>();

        // File operations engine + its conflict handler (safe default until the M1
        // "Confirm File Replace" dialog). Singleton so the undo stack persists.
        services.AddSingleton<IConflictHandler, DefaultConflictHandler>();
        services.AddSingleton<FileOperationService>();

        // Command seam between the UI and the file-ops engine (bevel-o2t). Transient: one per
        // window, owning that window's navigation history, selection, and clipboard.
        services.AddTransient<FileManagerController>();

        // File manager windows
        services.AddTransient<FileManagerView>();
        services.AddTransient<FileManagerWindow>();
    }
}