using System;
using System.IO;
using System.Text.Json;
using System.Windows;

namespace UnifiedPhotoBooth
{
    public static class SettingsManager
    {
        // Путь к файлу настроек в папке AppData
        private static readonly string SettingsFolder = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "UnifiedPhotoBooth");
            
        private static readonly string DefaultSettingsFilePath = Path.Combine(SettingsFolder, "settings.json");
        private static string _testSettingsFile;
        private static string SettingsFilePath => _testSettingsFile ?? DefaultSettingsFilePath;

        internal static IDisposable UseSettingsFileForTesting(string filePath)
        {
            var previous = _testSettingsFile;
            _testSettingsFile = Path.GetFullPath(filePath);
            return new SettingsFileScope(() => _testSettingsFile = previous);
        }

        private sealed class SettingsFileScope : IDisposable
        {
            private readonly Action _restore;
            public SettingsFileScope(Action restore) => _restore = restore;
            public void Dispose() => _restore();
        }
        
        // Метод для сохранения настроек
        public static bool SaveSettings(AppSettings settings)
        {
            try
            {
                ValidateSettings(settings);
                System.Diagnostics.Debug.WriteLine($"Сохранение настроек. Индекс камеры: {settings.CameraIndex}");
                
                System.Diagnostics.Debug.WriteLine($"Сохранение настроек. Индекс камеры: {settings.CameraIndex}");
                
                // Создаем директорию, если она не существует
                string folder = Path.GetDirectoryName(SettingsFilePath);
                if (!Directory.Exists(folder))
                {
                    Directory.CreateDirectory(folder);
                    System.Diagnostics.Debug.WriteLine($"Создана директория для настроек: {SettingsFolder}");
                }
                
                // Настройки сериализации JSON
                var options = new JsonSerializerOptions 
                { 
                    WriteIndented = true,
                    DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull
                };
                
                // Сериализуем настройки в JSON
                string json = JsonSerializer.Serialize(settings, options);
                System.Diagnostics.Debug.WriteLine($"Настройки сериализованы в JSON, размер: {json.Length} байт");
                
                // Используем атомарную запись через временный файл
                string tempPath = SettingsFilePath + ".tmp";
                File.WriteAllText(tempPath, json, System.Text.Encoding.UTF8);
                
                // Проверяем что временный файл создан успешно
                if (File.Exists(tempPath) && new FileInfo(tempPath).Length > 0)
                {
                    File.Move(tempPath, SettingsFilePath, overwrite: true);
                    System.Diagnostics.Debug.WriteLine($"Настройки успешно сохранены в {SettingsFilePath}");
                    return true;
                }
                
                System.Diagnostics.Debug.WriteLine("Ошибка: временный файл настроек не создан или пуст");
                return false;
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"Исключение при сохранении настроек: {ex.Message}\n{ex.StackTrace}");
                MessageBox.Show($"Ошибка при сохранении настроек: {ex.Message}", 
                    "Ошибка", MessageBoxButton.OK, MessageBoxImage.Error);
                return false;
            }
        }
        
        // Метод для загрузки настроек
        public static AppSettings LoadSettings()
        {
            try
            {
                System.Diagnostics.Debug.WriteLine($"Загрузка настроек из {SettingsFilePath}");
                
                // Проверяем существование файла настроек
                if (!File.Exists(SettingsFilePath))
                {
                    System.Diagnostics.Debug.WriteLine("Файл настроек не существует, создаем настройки по умолчанию");
                    // Если файла нет, создаем настройки по умолчанию
                    var defaultSettings = new AppSettings();
                    SaveSettings(defaultSettings); // Сохраняем настройки по умолчанию
                    return defaultSettings;
                }
                
                // Читаем JSON из файла
                string json = File.ReadAllText(SettingsFilePath, System.Text.Encoding.UTF8);
                System.Diagnostics.Debug.WriteLine($"Прочитан JSON файл настроек, размер: {json.Length} байт");
                
                // Проверяем, что JSON не пустой
                if (string.IsNullOrWhiteSpace(json))
                {
                    System.Diagnostics.Debug.WriteLine("JSON файл настроек пуст, создаем настройки по умолчанию");
                    return new AppSettings();
                }
                
                // Настройки десериализации
                var options = new JsonSerializerOptions
                {
                    AllowTrailingCommas = true,
                    ReadCommentHandling = JsonCommentHandling.Skip,
                    PropertyNameCaseInsensitive = true
                };
                
                // Десериализуем JSON в объект настроек
                var settings = JsonSerializer.Deserialize<AppSettings>(json, options);
                
                // Проверяем результат десериализации
                if (settings == null)
                {
                    System.Diagnostics.Debug.WriteLine("Ошибка десериализации настроек, создаем настройки по умолчанию");
                    return new AppSettings();
                }
                
                // Валидируем настройки
                ValidateSettings(settings);
                
                System.Diagnostics.Debug.WriteLine($"Настройки успешно загружены. Индекс камеры: {settings.CameraIndex}");
                return settings;
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"Исключение при загрузке настроек: {ex.Message}\n{ex.StackTrace}");
                MessageBox.Show($"Ошибка при загрузке настроек: {ex.Message}. Будут использованы настройки по умолчанию.", 
                    "Предупреждение", MessageBoxButton.OK, MessageBoxImage.Warning);
                return new AppSettings();
            }
        }
        
        // Метод для валидации настроек
        private static void ValidateSettings(AppSettings settings)
        {
            // Проверяем наличие списка позиций
            if (settings.PhotoPositions == null)
            {
                settings.PhotoPositions = new System.Collections.Generic.List<PhotoPosition>();
            }
            
            // Проверяем корректность числовых параметров
            if (settings.PhotoCount < 1 || settings.PhotoCount > 4) settings.PhotoCount = 4;
            if (settings.CameraIndex < 0) settings.CameraIndex = 0;
            if (settings.MicrophoneIndex < 0) settings.MicrophoneIndex = 0;
            settings.PreviewFps = PreviewFrameRate.Normalize(settings.PreviewFps);
            settings.PhotoOutputOrientation = PhotoLayout.NormalizeOrientation(settings.PhotoOutputOrientation);
            if (!PhotoLayout.ValidSize(settings.PhotoOutputWidth, settings.PhotoOutputHeight))
            {
                settings.PhotoOutputWidth = 1200;
                settings.PhotoOutputHeight = 1800;
            }
            if (!PhotoLayout.ValidSize(settings.PhotoLayoutWidth, settings.PhotoLayoutHeight))
            {
                settings.PhotoLayoutWidth = 1200;
                settings.PhotoLayoutHeight = 1800;
            }
            if (!double.IsFinite(settings.VideoFps) || settings.VideoFps < 1 || settings.VideoFps > 120) settings.VideoFps = 30;
            settings.TextElements ??= new System.Collections.Generic.List<TextElement>();
            if (settings.PhotoCountdownTime <= 0) settings.PhotoCountdownTime = 3;
            if (settings.VideoCountdownTime <= 0) settings.VideoCountdownTime = 3;
            if (settings.RecordingDuration <= 0) settings.RecordingDuration = 15;
            
            // Проверяем настройки принтера
            if (settings.PrintWidth <= 0) settings.PrintWidth = 10.16; // 4 дюйма
            if (settings.PrintHeight <= 0) settings.PrintHeight = 15.24; // 6 дюймов
            // PrintCopies больше не настраивается пользователем — держим значение по умолчанию 1
            if (settings.PrintCopies <= 0) settings.PrintCopies = 1;
            if (settings.PrintDpi <= 0) settings.PrintDpi = 300;
            
            // Проверка согласованности настроек принтера
            // Если заполнено поле PrinterName, но не заполнено SelectedPrinter, копируем значение
            if (!string.IsNullOrEmpty(settings.PrinterName) && string.IsNullOrEmpty(settings.SelectedPrinter))
            {
                settings.SelectedPrinter = settings.PrinterName;
            }
            // И наоборот
            else if (string.IsNullOrEmpty(settings.PrinterName) && !string.IsNullOrEmpty(settings.SelectedPrinter))
            {
                settings.PrinterName = settings.SelectedPrinter;
            }
            
            // Проверяем существование файлов
            if (!string.IsNullOrEmpty(settings.FrameTemplatePath) && !File.Exists(settings.FrameTemplatePath))
            {
                settings.FrameTemplatePath = null;
            }
            
            if (!string.IsNullOrEmpty(settings.OverlayImagePath) && !File.Exists(settings.OverlayImagePath))
            {
                settings.OverlayImagePath = null;
            }
        }
        
        // Метод для получения пути к файлу настроек (для диагностики)
        public static string GetSettingsFilePath()
        {
            return SettingsFilePath;
        }
    }
}
