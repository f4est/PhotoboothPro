using System;
using System.Collections.Generic;
using System.IO;
using System.Threading.Tasks;
using Google.Apis.Auth.OAuth2;
using Google.Apis.Drive.v3;
using Google.Apis.Drive.v3.Data;
using Google.Apis.Services;
using Google.Apis.Upload;
using System.Drawing;
using QRCoder;
using Google.Apis.Util.Store;
using System.Net;
using System.Net.NetworkInformation;
using System.Threading;
using System.Windows;
using ZXing;
using ZXing.QrCode;
using ZXing.QrCode.Internal;
using ZXing.Rendering;
using ZXing.Common;
using ZXing.Windows.Compatibility;

namespace UnifiedPhotoBooth
{
    public class GoogleDriveService
    {
        private const string SERVICE_ACCOUNT_FILE = "photoboothproject-459010-c725b2899f7f.json";
        private const string EVENTS_FOLDER_ID = "1oHDqcrZnRcnNCDwGsifDSGVQZjYqtf1S";
        private const string UNIVERSAL_FOLDER_ID = "1FR92J38OPdLZoCaKKZ6lW7EucdGtG624";

        private DriveService _driveService;
        private volatile bool _isOnline;
        private readonly LocalEventStore _events;
        private readonly Func<bool> _connectionProbe;
        
        // Публичное свойство для проверки наличия интернета
        public bool IsOnline => _isOnline;

        public GoogleDriveService() : this(null, null) { }

        internal GoogleDriveService(Func<bool> connectionProbe, string localStateDirectory)
        {
            _events = new LocalEventStore(localStateDirectory);
            _connectionProbe = connectionProbe;
            InitializeService();
        }

        public string GetCachedEventName(string eventId)
        {
            foreach (var item in _events.Load()) if (item.Value == eventId) return item.Key;
            return null;
        }

        private void InitializeService(bool checkConnection = true)
        {
            try
            {
                // Проверяем наличие интернета
                _isOnline = !checkConnection || (_connectionProbe ?? CheckForInternetConnection)();

                if (_isOnline)
                {
                    string[] scopes = { DriveService.Scope.Drive };
                    string applicationName = "PhotoBooth Application";
                    string credentialsPath = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, SERVICE_ACCOUNT_FILE);

                    // Проверяем, существует ли файл с учетными данными
                    if (!System.IO.File.Exists(credentialsPath))
                    {
                        // Работаем в автономном режиме, если нет файла credentials
                        _isOnline = false;
                        return;
                    }

                    // Аутентификация с использованием учетных данных службы
                    GoogleCredential credential;
                    using (var stream = new FileStream(credentialsPath, FileMode.Open, FileAccess.Read))
                    {
                        credential = GoogleCredential.FromStream(stream).CreateScoped(scopes);
                    }

                    // Создание службы Drive API
                    _driveService = new DriveService(new BaseClientService.Initializer()
                    {
                        HttpClientInitializer = credential,
                        ApplicationName = applicationName,
                    });
                    _driveService.HttpClient.Timeout = TimeSpan.FromSeconds(30);
                }
            }
            catch
            {
                // В случае ошибки установки соединения переходим в офлайн-режим
                _isOnline = false;
            }
        }

        private async Task EnsureUploadServiceAsync()
        {
            // A previous request failing does not mean the next one must fail. Reuse the
            // client and try Drive itself; ICMP may be blocked even with working internet.
            if (_driveService != null) return;
            await Task.Run(() => InitializeService(checkConnection: false)).ConfigureAwait(false);
            if (_driveService == null)
                throw new InvalidOperationException("Не настроен доступ к Google Drive. Проверьте файл ключа рядом с приложением. Файл съёмки сохранён локально.");
        }

        // Проверка наличия интернет-соединения
        private bool CheckForInternetConnection()
        {
            try
            {
                using (var ping = new Ping())
                {
                    var reply = ping.Send("8.8.8.8", 2000);
                    return reply?.Status == IPStatus.Success;
                }
            }
            catch
            {
                return false;
            }
        }

        // Получение списка событий
        public Dictionary<string, string> ListEvents()
        {
            var events = _events.Load();
            if (_isOnline && _driveService != null)
            {
                try
                {
                    using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
                    var request = _driveService.Files.List();
                    request.Q = $"'{EVENTS_FOLDER_ID}' in parents and mimeType='application/vnd.google-apps.folder' and trashed=false";
                    request.Fields = "files(id, name), nextPageToken";
                    request.PageSize = 1000;
                    do
                    {
                        var result = Task.Run(() => request.ExecuteAsync(timeout.Token)).GetAwaiter().GetResult();
                        if (result.Files != null) foreach (var file in result.Files) events[file.Name] = file.Id;
                        request.PageToken = result.NextPageToken;
                    } while (!string.IsNullOrEmpty(request.PageToken));
                }
                catch { _isOnline = false; }
            }
            if (events.Count == 0)
            {
                events["Локальное событие"] = "local_" + Guid.NewGuid().ToString("N");
            }
            _events.Remember(events);
            return events;
        }

        public string CreateEvent(string eventName)
        {
            if (_isOnline)
            {
                try
                {
                    // Создаем папку в Google Drive
                    var fileMetadata = new Google.Apis.Drive.v3.Data.File()
                    {
                        Name = eventName,
                        MimeType = "application/vnd.google-apps.folder",
                        Parents = new List<string> { EVENTS_FOLDER_ID }
                    };

                    var request = _driveService.Files.Create(fileMetadata);
                    request.Fields = "id";
                    using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
                    var file = Task.Run(() => request.ExecuteAsync(timeout.Token)).GetAwaiter().GetResult();
                    _events.Remember(new Dictionary<string, string> { [eventName] = file.Id });
                    return file.Id;
                }
                catch
                {
                    // В случае ошибки переходим в офлайн-режим
                    _isOnline = false;
                }
            }

            // Создаем локальное событие
            string localEventId = "local_" + Guid.NewGuid().ToString("N");
            _events.Remember(new Dictionary<string, string> { [eventName] = localEventId });
            return localEventId;
        }

        // Загрузка фото
        public async Task<UploadResult> UploadPhotoAsync(string filePath, string folderName, string eventFolderId, bool useLastFolder = false, string lastUniversalFolderId = null)
        {
            await EnsureUploadServiceAsync().ConfigureAwait(false);
            
            try
            {
                string fileName = Path.GetFileName(filePath);
                
                // Создаем уникальную индивидуальную папку для фото
                var individualFolderMetadata = new Google.Apis.Drive.v3.Data.File()
                {
                    Name = $"{Path.GetFileNameWithoutExtension(fileName)}_{System.DateTime.Now:yyyyMMdd_HHmmss}",
                    MimeType = "application/vnd.google-apps.folder",
                    Parents = new List<string> { UNIVERSAL_FOLDER_ID }
                };
                
                var folderRequest = _driveService.Files.Create(individualFolderMetadata);
                folderRequest.Fields = "id";
                var folder = await Task.Run(() => folderRequest.Execute());
                string folderId = folder.Id;
                
                // Загружаем файл в индивидуальную папку
                var fileMetadataUpload = new Google.Apis.Drive.v3.Data.File()
                {
                    Name = fileName,
                    Parents = new List<string> { folderId }
                };
                
                string universalFileId;
                using (var stream = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
                {
                    var uploadRequest = _driveService.Files.Create(fileMetadataUpload, stream, "");
                    uploadRequest.Fields = "id, webContentLink";
                    CheckUpload(await Task.Run(() => uploadRequest.Upload()));
                    
                    var uploadedFile = uploadRequest.ResponseBody;
                    universalFileId = uploadedFile.Id;
                    
                    // Устанавливаем публичные разрешения на файл
                    var permissionRequest = _driveService.Permissions.Create(
                        new Google.Apis.Drive.v3.Data.Permission()
                        {
                            Type = "anyone",
                            Role = "reader"
                        },
                        uploadedFile.Id);
                    await Task.Run(() => permissionRequest.Execute());
                    
                    // Устанавливаем публичные разрешения на папку
                    var folderPermissionRequest = _driveService.Permissions.Create(
                        new Google.Apis.Drive.v3.Data.Permission()
                        {
                            Type = "anyone",
                            Role = "reader"
                        },
                        folderId);
                    await Task.Run(() => folderPermissionRequest.Execute());
                }
                
                // Также копируем файл в общую папку события, если она задана
                if (!string.IsNullOrEmpty(eventFolderId) && !LocalMediaCatalog.IsLocalEvent(eventFolderId))
                {
                    var eventFileMetadata = new Google.Apis.Drive.v3.Data.File()
                    {
                        Name = fileName,
                        Parents = new List<string> { eventFolderId }
                    };
                    
                    using (var stream = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
                    {
                        var eventUploadRequest = _driveService.Files.Create(eventFileMetadata, stream, "");
                        CheckUpload(await Task.Run(() => eventUploadRequest.Upload()));
                    }
                }
                
                // Создаем QR-код для папки, а не для отдельного файла
                string qrUrl = $"https://drive.google.com/drive/folders/{folderId}";
                Bitmap qrCode = GenerateQrCode(qrUrl);
                
                // Сохраняем QR-код в локальный файл
                string qrFilePath = SaveQrCodeToFile(qrCode, filePath, fileName);
                
                // Загружаем QR-код в ту же папку Google Drive
                var qrFileMetadata = new Google.Apis.Drive.v3.Data.File()
                {
                    Name = Path.GetFileName(qrFilePath),
                    Parents = new List<string> { folderId }
                };
                
                using (var stream = new FileStream(qrFilePath, FileMode.Open))
                {
                    var qrUploadRequest = _driveService.Files.Create(qrFileMetadata, stream, "image/png");
                    CheckUpload(await Task.Run(() => qrUploadRequest.Upload()));
                }
                
                _isOnline = true;
                return new UploadResult
                {
                    FileId = universalFileId,
                    FolderId = folderId,
                    QrCode = qrCode,
                    Url = qrUrl
                };
            }
            catch (Exception ex)
            {
                _isOnline = false;
                throw new IOException("Не удалось загрузить файл в Google Drive. Локальный файл сохранён.", ex);
            }
        }

        // Загрузка видео
        public async Task<UploadResult> UploadVideoAsync(string filePath, string folderName, string eventFolderId, bool useLastFolder = false, string lastUniversalFolderId = null)
        {
            await EnsureUploadServiceAsync().ConfigureAwait(false);
            
            try
            {
                string fileName = Path.GetFileName(filePath);
                
                // Создаем уникальную индивидуальную папку для видео
                var individualFolderMetadata = new Google.Apis.Drive.v3.Data.File()
                {
                    Name = $"{Path.GetFileNameWithoutExtension(fileName)}_{System.DateTime.Now:yyyyMMdd_HHmmss}",
                    MimeType = "application/vnd.google-apps.folder",
                    Parents = new List<string> { UNIVERSAL_FOLDER_ID }
                };
                
                var folderRequest = _driveService.Files.Create(individualFolderMetadata);
                folderRequest.Fields = "id";
                var folder = await Task.Run(() => folderRequest.Execute());
                string folderId = folder.Id;
                
                // Загружаем файл в индивидуальную папку
                var fileMetadataUpload = new Google.Apis.Drive.v3.Data.File()
                {
                    Name = fileName,
                    Parents = new List<string> { folderId }
                };
                
                string universalFileId;
                using (var stream = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
                {
                    var uploadRequest = _driveService.Files.Create(fileMetadataUpload, stream, "video/mp4");
                    uploadRequest.Fields = "id, webContentLink";
                    CheckUpload(await Task.Run(() => uploadRequest.Upload()));
                    
                    var uploadedFile = uploadRequest.ResponseBody;
                    universalFileId = uploadedFile.Id;
                    
                    // Устанавливаем публичные разрешения на файл
                    var permissionRequest = _driveService.Permissions.Create(
                        new Google.Apis.Drive.v3.Data.Permission()
                        {
                            Type = "anyone",
                            Role = "reader"
                        },
                        uploadedFile.Id);
                    await Task.Run(() => permissionRequest.Execute());
                    
                    // Устанавливаем публичные разрешения на папку
                    var folderPermissionRequest = _driveService.Permissions.Create(
                        new Google.Apis.Drive.v3.Data.Permission()
                        {
                            Type = "anyone",
                            Role = "reader"
                        },
                        folderId);
                    await Task.Run(() => folderPermissionRequest.Execute());
                }
                
                // Также копируем файл в общую папку события, если она задана
                if (!string.IsNullOrEmpty(eventFolderId) && !LocalMediaCatalog.IsLocalEvent(eventFolderId))
                {
                    var eventFileMetadata = new Google.Apis.Drive.v3.Data.File()
                    {
                        Name = fileName,
                        Parents = new List<string> { eventFolderId }
                    };
                    
                    using (var stream = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
                    {
                        var eventUploadRequest = _driveService.Files.Create(eventFileMetadata, stream, "video/mp4");
                        CheckUpload(await Task.Run(() => eventUploadRequest.Upload()));
                    }
                }
                
                // Создаем QR-код для папки, а не для отдельного файла
                string qrUrl = $"https://drive.google.com/drive/folders/{folderId}";
                Bitmap qrCode = GenerateQrCode(qrUrl);
                
                // Сохраняем QR-код в локальный файл
                string qrFilePath = SaveQrCodeToFile(qrCode, filePath, fileName);
                
                // Загружаем QR-код в ту же папку Google Drive
                var qrFileMetadata = new Google.Apis.Drive.v3.Data.File()
                {
                    Name = Path.GetFileName(qrFilePath),
                    Parents = new List<string> { folderId }
                };
                
                using (var stream = new FileStream(qrFilePath, FileMode.Open))
                {
                    var qrUploadRequest = _driveService.Files.Create(qrFileMetadata, stream, "image/png");
                    CheckUpload(await Task.Run(() => qrUploadRequest.Upload()));
                }
                
                _isOnline = true;
                return new UploadResult
                {
                    FileId = universalFileId,
                    FolderId = folderId,
                    QrCode = qrCode,
                    Url = qrUrl
                };
            }
            catch (Exception ex)
            {
                _isOnline = false;
                throw new IOException("Не удалось загрузить файл в Google Drive. Локальный файл сохранён.", ex);
            }
        }

        // Загрузка файла в Google Drive
        private static void CheckUpload(Google.Apis.Upload.IUploadProgress progress)
        {
            if (progress.Status != Google.Apis.Upload.UploadStatus.Completed)
                throw new IOException("Google Drive не подтвердил загрузку файла.", progress.Exception);
        }

        private Bitmap GenerateQrCode(string content)
        {
            // Получаем настройки QR-кода из SettingsWindow
            var appSettings = SettingsWindow.AppSettings;
            
            // Создаем генератор QR-кода
            QRCoder.QRCodeGenerator qrGenerator = new QRCoder.QRCodeGenerator();
            QRCoder.QRCodeData qrCodeData = qrGenerator.CreateQrCode(content, QRCoder.QRCodeGenerator.ECCLevel.H);
            QRCoder.QRCode qrCode = new QRCoder.QRCode(qrCodeData);
            
            // Преобразуем цвета из строк в объекты цветов
            System.Drawing.Color qrForeColor = System.Drawing.ColorTranslator.FromHtml(appSettings.QrForegroundColor);
            System.Drawing.Color qrBackColor = System.Drawing.ColorTranslator.FromHtml(appSettings.QrBackgroundColor);
            
            // Создаем QR-код с настраиваемыми цветами
            Bitmap qrBitmap = qrCode.GetGraphic(20, qrForeColor, qrBackColor, false);
            
            // Изменяем размер QR-кода до настраиваемого
            int size = appSettings.QrCodeSize;
            Bitmap resizedQrBitmap = new Bitmap(size, size);
            using (System.Drawing.Graphics g = System.Drawing.Graphics.FromImage(resizedQrBitmap))
            {
                g.InterpolationMode = System.Drawing.Drawing2D.InterpolationMode.HighQualityBicubic;
                g.DrawImage(qrBitmap, new System.Drawing.Rectangle(0, 0, size, size));
            }
            
            // Если указан путь к логотипу и файл существует, добавляем логотип в центр QR-кода
            string logoPath = appSettings.QrLogoPath;
            if (!string.IsNullOrEmpty(logoPath) && System.IO.File.Exists(logoPath))
            {
                try
                {
                    // Загружаем логотип
                    Bitmap logo = new Bitmap(logoPath);
                    
                    // Определяем размер логотипа в процентах от размера QR-кода
                    int logoSizePercent = appSettings.QrLogoSize;
                    int logoWidth = (int)(size * logoSizePercent / 100.0);
                    int logoHeight = (int)(size * logoSizePercent / 100.0);
                    
                    // Масштабируем логотип до нужного размера
                    Bitmap resizedLogo = new Bitmap(logo, new System.Drawing.Size(logoWidth, logoHeight));
                    
                    // Рассчитываем позицию для вставки логотипа в центр QR-кода
                    int logoX = (size - logoWidth) / 2;
                    int logoY = (size - logoHeight) / 2;
                    
                    // Вставляем логотип в QR-код
                    using (System.Drawing.Graphics g = System.Drawing.Graphics.FromImage(resizedQrBitmap))
                    {
                        g.InterpolationMode = System.Drawing.Drawing2D.InterpolationMode.HighQualityBicubic;
                        g.DrawImage(resizedLogo, new System.Drawing.Rectangle(logoX, logoY, logoWidth, logoHeight));
                    }
                    
                    // Освобождаем ресурсы
                    logo.Dispose();
                    resizedLogo.Dispose();
                }
                catch (Exception ex)
                {
                    Console.WriteLine($"Ошибка при добавлении логотипа: {ex.Message}");
                }
            }
            
            return resizedQrBitmap;
        }
        
        // Сохранение QR-кода в файл
        private string SaveQrCodeToFile(Bitmap qrCode, string basePath, string fileName)
        {
            // Создаем путь для QR-кода в той же директории, что и оригинальный файл
            string qrFilePath = Path.Combine(Path.GetDirectoryName(basePath), 
                                           Path.GetFileNameWithoutExtension(fileName) + "_qr.png");
            
            // Сохраняем QR-код в файл
            qrCode.Save(qrFilePath, System.Drawing.Imaging.ImageFormat.Png);
            
            return qrFilePath;
        }
        
        // Получение файлов события из Google Drive
        public async Task<List<EventFileInfo>> GetEventFilesAsync(string eventFolderId)
        {
            var files = new List<EventFileInfo>();
            
            if (!_isOnline || _driveService == null || LocalMediaCatalog.IsLocalEvent(eventFolderId))
            {
                return files;
            }
            
            try
            {
                // Получаем все файлы из папки события
                var listRequest = _driveService.Files.List();
                listRequest.Q = $"'{eventFolderId}' in parents and trashed=false";
                listRequest.Fields = "files(id,name,mimeType,createdTime,webContentLink,thumbnailLink)";
                listRequest.OrderBy = "createdTime desc";
                
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
                var fileList = await listRequest.ExecuteAsync(timeout.Token);
                
                foreach (var file in fileList.Files)
                {
                    // Фильтруем только медиафайлы (фото и видео)
                    if (IsMediaFile(file.Name))
                    {
                        files.Add(new EventFileInfo
                        {
                            Id = file.Id,
                            Name = file.Name,
                            MimeType = file.MimeType,
                            CreatedTime = file.CreatedTimeDateTimeOffset?.DateTime,
                            DownloadUrl = file.WebContentLink,
                            ThumbnailUrl = file.ThumbnailLink
                        });
                    }
                }
            }
            catch (Exception ex)
            {
                _isOnline = false;
                System.Diagnostics.Debug.WriteLine($"Ошибка при получении файлов события: {ex.Message}");
            }
            
            return files;
        }
        
        private bool IsMediaFile(string fileName)
        {
            string extension = Path.GetExtension(fileName).ToLower();
            return extension == ".jpg" || extension == ".jpeg" || extension == ".png" || 
                   extension == ".mp4" || extension == ".avi" || extension == ".mov";
        }
    }

    public class UploadResult
    {
        public string FileId { get; set; }
        public string FolderId { get; set; }
        public Bitmap QrCode { get; set; }
        public string Url { get; set; }
    }
    
    public class EventFileInfo
    {
        public string Id { get; set; }
        public string Name { get; set; }
        public string MimeType { get; set; }
        public DateTime? CreatedTime { get; set; }
        public string DownloadUrl { get; set; }
        public string ThumbnailUrl { get; set; }
    }
}
