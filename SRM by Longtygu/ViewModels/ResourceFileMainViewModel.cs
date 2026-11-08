using SRM_by_Longtygu.Commands;
using SRM_by_Longtygu.Helpers;
using SRM_by_Longtygu.Models;
using SRM_by_Longtygu.Repositories;
using System;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Data;
using System.Windows.Input;

namespace SRM_by_Longtygu.ViewModels
{
    public class ResourceFileMainViewModel : ViewModelBase
    {
        private readonly IResourceFileRepository _repository;

        public ObservableCollection<ResourceFile> ResourceFiles { get; set; } = new ObservableCollection<ResourceFile>();

        public ICollectionView ResourceFilesView { get; }

        private string _searchText;
        public string SearchText
        {
            get => _searchText;
            set
            {
                if (SetProperty(ref _searchText, value))
                {
                    ResourceFilesView.Refresh();
                }
            }
        }

        private ResourceFile _selectedResource;
        public ResourceFile SelectedResource { get => _selectedResource; set => SetProperty(ref _selectedResource, value); }

        public ICommand OpenFolderCommand { get; }
        public ICommand AddResourceCommand { get; }
        public ICommand EditResourceCommand { get; }
        public ICommand DeleteResourceCommand { get; }
        public ICommand CleanOrphansCommand { get; }
        public string CleanOrphansLabel => LT("ResourceFile_CleanOrphans", "Dọn thư mục thừa");
        public string CleanOrphansTip => LT("ResourceFile_CleanOrphansTip", "Tìm và xóa các thư mục trong Library\\Resources không còn thuộc tài nguyên nào");

        public ResourceFileMainViewModel(IResourceFileRepository repository)
        {
            _repository = repository;

            ResourceFilesView = CollectionViewSource.GetDefaultView(ResourceFiles);
            ResourceFilesView.Filter = FilterResource;

            CleanOrphansCommand = new RelayCommand(async _ => await CleanOrphanFoldersAsync());

            OpenFolderCommand = new RelayCommand(folderPath =>
            {
                if (folderPath is string path)
                {
                    // Lớp bảo vệ thứ 2: Đảm bảo đường dẫn mở luôn khớp với vị trí app hiện tại
                    string validPath = GetAbsoluteFolderPath(path);

                    if (!string.IsNullOrEmpty(validPath) && Directory.Exists(validPath))
                        Process.Start("explorer.exe", validPath);
                    else
                        MessageBox.Show(Loc.T("ResourceFile_TheLocalFolderOf") + "\n" + Loc.F("ResourceFile_SearchPath0", validPath), Loc.T("Common_Error"), MessageBoxButton.OK, MessageBoxImage.Error);
                }
            });

            DeleteResourceCommand = new RelayCommand(param =>
            {
                if (param is ResourceFile file)
                {
                    var result = MessageBox.Show(Loc.F("ResourceFile_AreYouSureYou", file.Name), Loc.T("PresetMain_ConfirmDeletion"), MessageBoxButton.YesNo, MessageBoxImage.Warning);
                    if (result == MessageBoxResult.Yes)
                    {
                        _repository.Delete(file.Id);
                        ResourceFiles.Remove(file);

                        // Xóa luôn bản sao vật lý trong Library\\Resources để không chiếm dung lượng ổ/USB
                        DeleteResourceFolderInBackground(file.FolderPath, file.Id);

                        if (SelectedResource == file)
                            SelectedResource = null;
                    }
                }
            });

            AddResourceCommand = new RelayCommand(async _ =>
            {
                var editorVM = new ResourceFileEditorViewModel(null);
                var modal = new Views.ResourceFileEditorWindow { DataContext = editorVM };

                var mainWin = Application.Current.Windows.OfType<MainWindow>().FirstOrDefault();
                if (mainWin != null)
                {
                    modal.Owner = mainWin;
                }

                if (modal.ShowDialog() == true)
                {
                    Mouse.OverrideCursor = Cursors.Wait;
                    try
                    {
                        string localFolderPath = await CopySourceToLibraryAsync(editorVM, existingFolderPath: null);

                        var newFile = new ResourceFile
                        {
                            Name = editorVM.Name,
                            Category = editorVM.Category,
                            FileName = editorVM.FileName,
                            Size = editorVM.Size,
                            Description = editorVM.Description,
                            IconPath = editorVM.IconPath,
                            FolderPath = localFolderPath,
                            AddedDate = DateTime.Now
                        };

                        _repository.Add(newFile);
                        LoadData();
                    }
                    catch (Exception ex)
                    {
                        MessageBox.Show(Loc.T("ResourceFile_Error") + ex.Message, Loc.T("ResourceFile_CopyError"), MessageBoxButton.OK, MessageBoxImage.Error);
                    }
                    finally
                    {
                        Mouse.OverrideCursor = null;
                    }
                }
            });

            EditResourceCommand = new RelayCommand(async param =>
            {
                if (param is ResourceFile file)
                {
                    var editorVM = new ResourceFileEditorViewModel(file);
                    var modal = new Views.ResourceFileEditorWindow { DataContext = editorVM };

                    var mainWin = Application.Current.Windows.OfType<MainWindow>().FirstOrDefault();
                    if (mainWin != null)
                    {
                        modal.Owner = mainWin;
                    }

                    if (modal.ShowDialog() == true)
                    {
                        Mouse.OverrideCursor = Cursors.Wait;
                        try
                        {
                            string oldFolderPath = file.FolderPath;
                            string folderPath = await CopySourceToLibraryAsync(editorVM, existingFolderPath: file.FolderPath);

                            file.Name = editorVM.Name;
                            file.Category = editorVM.Category;
                            file.FileName = editorVM.FileName;
                            file.Size = editorVM.Size;
                            file.Description = editorVM.Description;
                            file.IconPath = editorVM.IconPath;
                            file.FolderPath = folderPath;

                            _repository.Update(file);
                            LoadData();

                            // Đổi nguồn -> thư mục cũ không còn được tham chiếu: dọn sau khi đã cập nhật CSDL thành công
                            if (!SameResourceFolder(oldFolderPath, folderPath))
                                DeleteResourceFolderInBackground(oldFolderPath, file.Id);
                        }
                        catch (Exception ex)
                        {
                            MessageBox.Show(Loc.T("ResourceFile_Error") + ex.Message, Loc.T("ResourceFile_CopyError"), MessageBoxButton.OK, MessageBoxImage.Error);
                        }
                        finally
                        {
                            Mouse.OverrideCursor = null;
                        }
                    }
                }
            });

            LoadData();
        }

        // Lấy chữ theo ngôn ngữ; chưa có khóa trong từ điển thì dùng chữ dự phòng
        private static string LT(string key, string fallback)
        {
            string text = Loc.T(key);
            return string.IsNullOrEmpty(text) || string.Equals(text, key, StringComparison.Ordinal) ? fallback : text;
        }

        private static string FormatBytes(long bytes)
        {
            string[] units = { "B", "KB", "MB", "GB", "TB" };
            double v = bytes;
            int i = 0;
            while (v >= 1024 && i < units.Length - 1) { v /= 1024; i++; }
            return v.ToString(i == 0 ? "0" : "0.##", System.Globalization.CultureInfo.InvariantCulture) + " " + units[i];
        }

        private static bool SameResourceFolder(string a, string b)
        {
            if (string.IsNullOrWhiteSpace(a) || string.IsNullOrWhiteSpace(b)) return false;
            return string.Equals(new DirectoryInfo(a).Name, new DirectoryInfo(b).Name, StringComparison.OrdinalIgnoreCase);
        }

        // Xóa thư mục tài nguyên vật lý, chỉ khi: nằm dưới Library\\Resources của app VÀ không còn dòng nào khác tham chiếu.
        private void DeleteResourceFolderInBackground(string savedPath, int excludeId)
        {
            if (string.IsNullOrWhiteSpace(savedPath)) return;
            _ = Task.Run(() =>
            {
                try
                {
                    string folderName = new DirectoryInfo(savedPath).Name;
                    if (string.IsNullOrWhiteSpace(folderName)) return;

                    foreach (var other in _repository.GetAll())
                    {
                        if (other.Id == excludeId || string.IsNullOrWhiteSpace(other.FolderPath)) continue;
                        if (string.Equals(new DirectoryInfo(other.FolderPath).Name, folderName, StringComparison.OrdinalIgnoreCase)) return;
                    }

                    string root = Path.GetFullPath(Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "Library", "Resources"));
                    string target = Path.GetFullPath(Path.Combine(root, folderName));
                    string rootWithSep = root.TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
                    if (!target.StartsWith(rootWithSep, StringComparison.OrdinalIgnoreCase)) return;
                    if (Directory.Exists(target)) Directory.Delete(target, true);
                }
                catch { /* File đang bị khóa: giữ lại, dọn sau bằng nút "Dọn thư mục thừa" */ }
            });
        }

        // Liệt kê thư mục trong Library\\Resources không còn dòng CSDL nào tham chiếu, hỏi xác nhận rồi xóa.
        private async Task CleanOrphanFoldersAsync()
        {
            string title = LT("ResourceFile_CleanOrphans", "Dọn thư mục thừa");
            try
            {
                string root = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "Library", "Resources");
                if (!Directory.Exists(root))
                {
                    MessageBox.Show(LT("ResourceFile_NoOrphans", "Không có thư mục thừa."), title, MessageBoxButton.OK, MessageBoxImage.Information);
                    return;
                }

                var used = new System.Collections.Generic.HashSet<string>(StringComparer.OrdinalIgnoreCase);
                foreach (var r in _repository.GetAll())
                {
                    if (!string.IsNullOrWhiteSpace(r.FolderPath))
                        used.Add(new DirectoryInfo(r.FolderPath).Name);
                }

                var cutoff = DateTime.Now.AddMinutes(-60);
                System.Collections.Generic.List<(string Full, string Name, long Bytes)> orphans;
                Mouse.OverrideCursor = Cursors.Wait;
                try
                {
                    orphans = await Task.Run(() =>
                    {
                        var list = new System.Collections.Generic.List<(string Full, string Name, long Bytes)>();
                        foreach (var dir in new DirectoryInfo(root).EnumerateDirectories())
                        {
                            if (used.Contains(dir.Name)) continue;
                            if (dir.CreationTime > cutoff) continue; // vừa tạo hoặc đang chép dở: bỏ qua
                            long bytes = 0;
                            try
                            {
                                foreach (var f in dir.EnumerateFiles("*", SearchOption.AllDirectories))
                                {
                                    try { bytes += f.Length; } catch { }
                                }
                            }
                            catch { }
                            list.Add((dir.FullName, dir.Name, bytes));
                        }
                        return list;
                    });
                }
                finally { Mouse.OverrideCursor = null; }

                if (orphans.Count == 0)
                {
                    MessageBox.Show(LT("ResourceFile_NoOrphans", "Không có thư mục thừa."), title, MessageBoxButton.OK, MessageBoxImage.Information);
                    return;
                }

                var sb = new System.Text.StringBuilder();
                sb.AppendLine(string.Format(LT("ResourceFile_OrphansFound", "Tìm thấy {0} thư mục không còn thuộc tài nguyên nào, tổng {1}:"), orphans.Count, FormatBytes(orphans.Sum(o => o.Bytes))));
                sb.AppendLine();
                foreach (var o in orphans.OrderByDescending(x => x.Bytes).Take(10))
                    sb.AppendLine("- " + o.Name + "  (" + FormatBytes(o.Bytes) + ")");
                if (orphans.Count > 10) sb.AppendLine("...");
                if (used.Count == 0)
                {
                    sb.AppendLine();
                    sb.AppendLine(LT("ResourceFile_OrphansNoRows", "CẢNH BÁO: CSDL không có tài nguyên nào nên mọi thư mục đều bị coi là thừa."));
                }
                sb.AppendLine();
                sb.AppendLine(LT("ResourceFile_OrphansAskDelete", "Xóa vĩnh viễn các thư mục này?"));

                var answer = MessageBox.Show(sb.ToString(), title, MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No);
                if (answer != MessageBoxResult.Yes) return;

                long freed = 0;
                int failed = 0;
                Mouse.OverrideCursor = Cursors.Wait;
                try
                {
                    await Task.Run(() =>
                    {
                        foreach (var o in orphans)
                        {
                            try { Directory.Delete(o.Full, true); freed += o.Bytes; }
                            catch { failed++; }
                        }
                    });
                }
                finally { Mouse.OverrideCursor = null; }

                string done = string.Format(LT("ResourceFile_OrphansDone", "Đã giải phóng {0}."), FormatBytes(freed));
                if (failed > 0)
                    done += "\n" + string.Format(LT("ResourceFile_OrphansFailed", "{0} thư mục không xóa được (có thể đang được mở)."), failed);
                MessageBox.Show(done, title, MessageBoxButton.OK, MessageBoxImage.Information);
            }
            catch (Exception ex)
            {
                MessageBox.Show(ex.Message, title, MessageBoxButton.OK, MessageBoxImage.Error);
            }
        }

        private async Task<string> CopySourceToLibraryAsync(ResourceFileEditorViewModel editorVM, string existingFolderPath)
        {
            if (string.IsNullOrEmpty(editorVM.SourceFilePath))
                return existingFolderPath ?? "";

            string baseDir = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "Library", "Resources");
            string baseNameForFolder = editorVM.IsSourceFolder
                ? new DirectoryInfo(editorVM.SourceFilePath).Name
                : Path.GetFileNameWithoutExtension(editorVM.FileName);

            string uniqueFolder = Guid.NewGuid().ToString("N").Substring(0, 8) + "_" + baseNameForFolder;
            foreach (char c in Path.GetInvalidFileNameChars()) uniqueFolder = uniqueFolder.Replace(c, '_');

            string localFolderPath = Path.Combine(baseDir, uniqueFolder);
            Directory.CreateDirectory(localFolderPath);

            try
            {
                if (editorVM.IsSourceFolder)
                {
                    if (!Directory.Exists(editorVM.SourceFilePath))
                        throw new DirectoryNotFoundException(Loc.T("ResourceFile_SourceFolderNotFound") + editorVM.SourceFilePath);

                    DiskSpaceGuard.EnsureCanStoreFolder(editorVM.SourceFilePath, localFolderPath);
                    await Task.Run(() => CopyDirectoryRecursive(editorVM.SourceFilePath, localFolderPath));
                }
                else
                {
                    if (!File.Exists(editorVM.SourceFilePath))
                        throw new FileNotFoundException(Loc.T("ResourceFile_SourceFileNotFound") + editorVM.SourceFilePath);

                    DiskSpaceGuard.EnsureCanStore(localFolderPath, new FileInfo(editorVM.SourceFilePath).Length);
                    string destFile = Path.Combine(localFolderPath, editorVM.FileName);
                    await Task.Run(() => SafeFileCopy.Copy(editorVM.SourceFilePath, destFile, true));
                }
            }
            catch
            {
                // Chép lỗi giữa chừng: xóa thư mục vừa tạo để không để lại file dở dang chiếm dung lượng
                try { if (Directory.Exists(localFolderPath)) Directory.Delete(localFolderPath, true); } catch { }
                throw;
            }

            return localFolderPath;
        }

        private static void CopyDirectoryRecursive(string sourceDir, string destDir)
        {
            Directory.CreateDirectory(destDir);

            foreach (string filePath in Directory.GetFiles(sourceDir))
            {
                string destFile = Path.Combine(destDir, Path.GetFileName(filePath));
                SafeFileCopy.Copy(filePath, destFile, true);
            }

            foreach (string subDir in Directory.GetDirectories(sourceDir))
            {
                string destSubDir = Path.Combine(destDir, Path.GetFileName(subDir));
                CopyDirectoryRecursive(subDir, destSubDir);
            }
        }

        private bool FilterResource(object obj)
        {
            if (string.IsNullOrWhiteSpace(SearchText)) return true;
            if (!(obj is ResourceFile file)) return false;

            string keyword = SearchText.Trim();

            return Contains(file.Name, keyword)
                || Contains(file.FileName, keyword)
                || Contains(file.Category, keyword)
                || SRM_by_Longtygu.Services.CategoryCatalog.Matches(file.Category, keyword)
                || Contains(file.Description, keyword);
        }

        private static bool Contains(string source, string keyword)
        {
            if (string.IsNullOrEmpty(source)) return false;
            return source.IndexOf(keyword, StringComparison.OrdinalIgnoreCase) >= 0;
        }

        /// <summary>
        /// Hàm helper để chuẩn hóa lại đường dẫn động theo máy tính hiện tại
        /// </summary>
        private string GetAbsoluteFolderPath(string savedPath)
        {
            if (string.IsNullOrWhiteSpace(savedPath)) return null;

            string folderName = new DirectoryInfo(savedPath).Name;
            return Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "Library", "Resources", folderName);
        }

        private void LoadData()
        {
            int? previousSelectedId = SelectedResource?.Id;

            ResourceFiles.Clear();
            var dataFromDb = _repository.GetAll();

            foreach (var item in dataFromDb)
            {
                // [Self-Healing] Tự động cập nhật đường dẫn chính xác cho phần mềm Portable.
                // Khi đem sang máy tính khác, BaseDirectory thay đổi nhưng DataGrid vẫn lấy dc đường dẫn mới nhất.
                if (!string.IsNullOrWhiteSpace(item.FolderPath))
                {
                    item.FolderPath = GetAbsoluteFolderPath(item.FolderPath);
                }

                ResourceFiles.Add(item);
            }

            SelectedResource = previousSelectedId.HasValue
                ? ResourceFiles.FirstOrDefault(f => f.Id == previousSelectedId.Value)
                : null;
        }
    }
}