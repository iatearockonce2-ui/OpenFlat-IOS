using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.IO;
using System.Linq;
using System.Reactive;
using System.Reactive.Linq;
using System.Threading;
using System.Threading.Tasks;
using DynamicData.Binding;
using IconPacks.Avalonia.PhosphorIcons;
using OpenUtau.Core;
using OpenUtau.Core.Ustx;
using OpenUtauMobile.Controls;
using OpenUtauMobile.Helpers;
using OpenUtauMobile.Services;
using OpenUtauMobile.Services.Dialogs;
using OpenUtauMobile.Services.SingerPlugins;
using OpenUtauMobile.Storage;
using ReactiveUI;
using ReactiveUI.Fody.Helpers;

namespace OpenUtauMobile.ViewModels
{
    /// <summary>歌手管理及显式安装器路由，不根据文件内容选择安装器。</summary>
    public sealed class SingerManagementViewModel : NavigateViewModelBase, IDisposable
    {
        private const string moreId = "host:more-installers";
        private bool selecting;
        private readonly CancellationTokenSource lifetime = new();
        private bool disposed;
        public ReactiveCommand<Unit, Unit> BackCommand { get; }
        public ReactiveCommand<Unit, Unit> AddSingerCommand { get; }
        public ReactiveCommand<Unit, Unit> RefreshCommand { get; }
        [Reactive] public bool IsRefreshing { get; private set; }
        /// <summary>Shows the user the dedicated folder used for native VOCALOID banks.</summary>
        public bool ShowVocaloidFolderHint => OperatingSystem.IsIOS();
        public string VocaloidVoicebanksFolder => PathManager.Inst.VocaloidVoicebanksPath;
        public ReactiveCommand<USinger, Unit> OpenSingerCommand { get; }
        public ObservableCollectionExtended<USinger> Singers { get; } = [];
        [Reactive] public IReadOnlyList<FabMenuAction> InstallerActions { get; private set; } = [];
        [Reactive] public bool IsMenuExpanded { get; set; }

        public SingerManagementViewModel(MainViewModel navigator) : base(navigator)
        {
            BackCommand = ReactiveCommand.Create(() => Navigator.NavigateBack(this));
            AddSingerCommand = ReactiveCommand.CreateFromTask(() => ChooseInstallerAsync());
            RefreshCommand = ReactiveCommand.CreateFromTask(ReloadSingersAsync, this.WhenAnyValue(item => item.IsRefreshing).Select(value => !value));
            OpenSingerCommand = ReactiveCommand.Create<USinger>(singer => Navigator.Navigate(new SingerDetailViewModel(Navigator, singer)));
            SingerDiscoveryService.Instance.Changed += RefreshSnapshot;
            RefreshSnapshot();
        }

        /// <summary>菜单只合并展示信息，内置业务不通过插件契约调用。</summary>
        private sealed record InstallChoice(string Id, string DisplayName, ImmutableArray<string> Extensions, string? IconKey = null);

        private static InstallChoice[] NativeVocaloidInstallers =>
            OperatingSystem.IsIOS()
                ? [new InstallChoice("builtin:vocaloid-folder", "VOCALOID 6 / 7 Voicebank Folder", [])]
                : [];

        private static InstallChoice[] Installers() =>
        [
            .. BuiltinSingerInstallers.All.Select(item => new InstallChoice(item.Id, item.DisplayName, item.Extensions)),
            .. NativeVocaloidInstallers,
            .. SingerPluginService.Registry.Snapshot.Installers.Values
                .OrderBy(item => item.Descriptor.DisplayName, StringComparer.CurrentCulture)
                .ThenBy(item => item.Descriptor.Id, StringComparer.Ordinal)
                .Select(item => new InstallChoice(item.Descriptor.Id, item.Descriptor.DisplayName,
                    item.Descriptor.Extensions, item.Descriptor.IconKey)),
        ];

        /// <summary>仅识别宿主能接收的拖放文件后缀，不选择安装器。</summary>
        public static bool IsInstallPackagePath(string path) => Installers().Any(installer =>
            installer.Extensions.Any(extension => path.EndsWith(extension, StringComparison.OrdinalIgnoreCase)));

        /// <summary>手动重扫目录，发布后由变更通知更新列表。</summary>
        private async Task ReloadSingersAsync()
        {
            IsRefreshing = true;
            try
            {
                await SingerDiscoveryService.Instance.RefreshAsync(lifetime.Token);
            }
            catch (OperationCanceledException) when (lifetime.IsCancellationRequested) { }
            catch (Exception exception) { if (!disposed) ShowError(exception); }
            finally { IsRefreshing = false; }
        }

        private void RefreshSnapshot()
        {
            Singers.Load(SingerListHelper.GetOrderedSingers());
            InstallChoice[] installers = Installers();
            List<FabMenuAction> actions = [.. installers.Take(installers.Length > 6 ? 5 : 6).Select(item =>
                new FabMenuAction(item.Id, item.DisplayName,
                    Enum.TryParse(item.IconKey, out PackIconPhosphorIconsKind icon) && Enum.IsDefined(icon)
                        ? icon : PackIconPhosphorIconsKind.DownloadSimple))];
            if (installers.Length > 6) actions.Add(new(moreId, L.S("SingerSetup.MoreInstallers"), PackIconPhosphorIconsKind.DotsThree));
            InstallerActions = actions;
        }

        /// <summary>菜单直接指定安装器；更多项复用现有搜索列表。</summary>
        public Task InvokeInstallerAsync(string id) => id == moreId ? ChooseInstallerAsync(overflowOnly: true) : InstallSelectedAsync(id);

        /// <summary>桌面拖放也必须手动选择，不按后缀自动挑选安装器。</summary>
        public async Task ChooseInstallerAsync(string? sourcePath = null, bool overflowOnly = false)
        {
            if (selecting) return;
            selecting = true;
            try
            {
                InstallChoice[] options = overflowOnly ? [.. Installers().Skip(5)] : Installers();
                if (options.Length == 0) return;
                string? selected = null;
                using GraphItemPickerViewModel picker = new(L.S("SingerSetup.SelectInstaller"), "",
                    [.. options.Select(item => new GraphPickerItem(item.Id, item.DisplayName,
                        string.Join(", ", item.Extensions)))], item => { selected = item.Key; return null; },
                    searchHint: L.S("SingerSetup.SearchInstaller"));
                if (await PopupService.Show<bool>(new GraphItemPickerPopup(), picker) == true && selected != null)
                    await OpenInstallerAsync(selected, sourcePath);
            }
            catch (Exception exception) { ShowError(exception); }
            finally { selecting = false; }
        }

        private async Task InstallSelectedAsync(string id)
        {
            if (selecting) return;
            selecting = true;
            try { await OpenInstallerAsync(id, null); }
            catch (Exception exception) { ShowError(exception); }
            finally { selecting = false; }
        }

        private async Task OpenInstallerAsync(string id, string? sourcePath)
        {
            InstallChoice? choice = Installers().FirstOrDefault(item => item.Id == id);
            if (choice == null) return;
            if (id == "builtin:vocaloid-folder")
            {
                string folder = sourcePath ?? await FilePicker.PickFolderAsync("Select a VOCALOID 6 / 7 voicebank folder");
                if (!string.IsNullOrEmpty(folder)) await ImportVocaloidFolderAsync(folder);
                return;
            }
            string path = sourcePath ?? await FilePicker.PickSingleFileAsync(L.S("FilePicker.SelectSingerFile"),
                [.. choice.Extensions.Select(extension => "*" + extension)]);
            if (string.IsNullOrEmpty(path)) return;
            BuiltinSingerInstaller? builtin = BuiltinSingerInstallers.All.FirstOrDefault(item => item.Id == id);
            if (builtin != null)
            {
                NavigateViewModelBase setup = id switch
                {
                    "builtin:utau" => new UtauSingerSetupViewModel(Navigator, path),
                    "builtin:diffsinger" => new DiffSingerSetupViewModel(Navigator, path),
                    "builtin:enunu" => new EnunuSingerSetupViewModel(Navigator, path),
                    "builtin:neutrino" => new NeutrinoSingerSetupViewModel(Navigator, path),
                    _ => new SingleFileSingerSetupViewModel(Navigator, builtin, path),
                };
                Navigator.Navigate(setup);
            }
            else if (SingerPluginService.Registry.Snapshot.Installers.TryGetValue(id, out RegisteredSingerInstaller? plugin))
            {
                Navigator.Navigate(new PluginSingerSetupViewModel(Navigator, plugin, path));
            }
        }


        /// <summary>Imports a folder containing VOCALOID6 packages/raw models and/or VOCALOID7 banks.</summary>
        private async Task ImportVocaloidFolderAsync(string sourcePath)
        {
            string source = Path.TrimEndingDirectorySeparator(Path.GetFullPath(sourcePath));
            if (!Directory.Exists(source)) throw new DirectoryNotFoundException(source);

            // OpenV7 resolves the shared VOCALOID7.vtmg relative to each bank:
            // <VOCALOID7 root>/VoiceBank/<bank>/../../Model/VOCALOID7.vtmg.
            // If the user picked a bank folder or the VoiceBank folder, import
            // the enclosing VOCALOID7 root so the sibling Model directory is
            // retained. Copying only the bank produces an entry that scans but
            // cannot render.
            string? v7Root = FindVocaloid7Root(source);
            if (v7Root != null) source = v7Root;
            else if (ContainsVocaloid7Manifest(source))
                throw new IOException(
                    "This VOCALOID 7 bank depends on shared model files. Select the VOCALOID7 folder containing both VoiceBank and Model, or place that complete folder in the VOCALOID voicebank directory.");

            string[] roots = PathManager.Inst.SingersPaths
                .Append(PathManager.Inst.VocaloidVoicebanksPath)
                .Select(Path.GetFullPath).ToArray();
            if (roots.Any(root => IsSameOrChild(source, root)))
            {
                await SingerDiscoveryService.Instance.RefreshAsync(lifetime.Token);
                return;
            }

            // Keep VOCALOID banks in the dedicated drop-in directory so manual
            // placement and the in-app installer share the same discovery path.
            string destinationRoot = Path.GetFullPath(PathManager.Inst.VocaloidVoicebanksPath);
            Directory.CreateDirectory(destinationRoot);
            if (IsSameOrChild(destinationRoot, source))
                throw new IOException("Select a voicebank folder, not a parent folder containing the entire singers directory.");

            Directory.CreateDirectory(destinationRoot);
            string name = Path.GetFileName(source);
            if (string.IsNullOrWhiteSpace(name)) throw new IOException("The selected folder has no usable name.");
            string destination = Path.Combine(destinationRoot, name);
            for (int suffix = 2; Directory.Exists(destination) || File.Exists(destination); suffix++)
                destination = Path.Combine(destinationRoot, $"{name} ({suffix})");

            await Task.Run(() =>
            {
                try
                {
                    Directory.Move(source, destination);
                }
                catch (IOException)
                {
                    // Stage a cross-volume copy beside the final destination. A
                    // failed copy must never leave a half-installed bank that the
                    // discovery scanner could mistake for a valid installation.
                    string staging = destination + ".installing-" + Guid.NewGuid().ToString("N");
                    try
                    {
                        CopyVoicebankDirectory(source, staging);
                        Directory.Move(staging, destination);
                    }
                    catch
                    {
                        try { if (Directory.Exists(staging)) Directory.Delete(staging, recursive: true); }
                        catch { }
                        throw;
                    }
                }
            }, lifetime.Token);
            await SingerDiscoveryService.Instance.RefreshAsync(lifetime.Token);
        }

        private static bool ContainsVocaloid7Manifest(string directory)
        {
            try
            {
                return Directory.GetFiles(directory, "*.vmanifest", SearchOption.AllDirectories).Length > 0;
            }
            catch
            {
                return Directory.GetFiles(directory, "*.vmanifest", SearchOption.TopDirectoryOnly).Length > 0;
            }
        }

        private static string? FindVocaloid7Root(string selectedDirectory)
        {
            DirectoryInfo? current = new DirectoryInfo(Path.GetFullPath(selectedDirectory));
            for (int depth = 0; current != null && depth < 6; depth++, current = current.Parent)
            {
                string candidate = current.FullName;
                string voiceBank = Path.Combine(candidate, "VoiceBank");
                string model = Path.Combine(candidate, "Model");
                string sharedTimingModel = Path.Combine(model, "VOCALOID7.vtmg");
                if (!Directory.Exists(voiceBank) || !Directory.Exists(model) || !File.Exists(sharedTimingModel))
                    continue;

                try
                {
                    if (Directory.GetFiles(voiceBank, "*.vmanifest", SearchOption.AllDirectories).Length > 0)
                        return candidate;
                }
                catch
                {
                    // A restricted or partially readable tree is not a valid
                    // complete import root; let the caller show the setup hint.
                }
            }
            return null;
        }

        private static bool IsSameOrChild(string path, string root)
        {
            string normalizedRoot = Path.TrimEndingDirectorySeparator(Path.GetFullPath(root));
            string normalizedPath = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
            StringComparison comparison = OperatingSystem.IsWindows()
                ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
            return normalizedPath.Equals(normalizedRoot, comparison)
                || normalizedPath.StartsWith(normalizedRoot + Path.DirectorySeparatorChar, comparison);
        }

        private static void CopyVoicebankDirectory(string source, string destination)
        {
            Directory.CreateDirectory(destination);
            foreach (string file in Directory.GetFiles(source))
            {
                if ((File.GetAttributes(file) & FileAttributes.ReparsePoint) != 0) continue;
                File.Copy(file, Path.Combine(destination, Path.GetFileName(file)), overwrite: false);
            }
            foreach (string directory in Directory.GetDirectories(source))
            {
                if ((File.GetAttributes(directory) & FileAttributes.ReparsePoint) != 0) continue;
                CopyVoicebankDirectory(directory, Path.Combine(destination, Path.GetFileName(directory)));
            }
        }

        private static void ShowError(Exception exception) => ErrorDialogService.Show(new ErrorDialogViewModel(new ErrorMessageNotification(exception)));
        public override void OnBackRequested()
        {
            if (IsMenuExpanded) IsMenuExpanded = false;
            else base.OnBackRequested();
        }
        public void Dispose()
        {
            disposed = true;
            lifetime.Cancel();
            SingerDiscoveryService.Instance.Changed -= RefreshSnapshot;
            BackCommand.Dispose(); AddSingerCommand.Dispose(); RefreshCommand.Dispose(); OpenSingerCommand.Dispose();
        }
    }
}
