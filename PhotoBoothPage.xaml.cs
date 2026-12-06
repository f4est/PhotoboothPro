using System;
using System.Collections.Generic;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using System.IO;
using System.Threading.Tasks;
using System.Drawing;
using OpenCvSharp;
using OpenCvSharp.WpfExtensions;
using System.Windows.Media;
using System.Diagnostics;
using Point = OpenCvSharp.Point;
using Rect = OpenCvSharp.Rect;
using System.Printing;
using System.Windows.Documents;

namespace UnifiedPhotoBooth
{
    public partial class PhotoBoothPage : Page
    {
        private GoogleDriveService _driveService;
        private string _eventFolderId;
        private string _eventName;
        
        private VideoCapture _capture;
        private DispatcherTimer _previewTimer;
        private volatile bool _previewRunning;
        private System.Threading.CancellationTokenSource _captureCts;
        private Task _captureTask;
        private Task _previewStopTask = Task.CompletedTask;
        private readonly object _frameLock = new object();
        private Mat _latestFrame;
        private long _latestFrameTime;
        private readonly PreviewFrameBuffer _previewFrames = new PreviewFrameBuffer();
        private string _previewFailure;
        
        private int _currentPhotoIndex = 0;
        private List<Mat> _capturedPhotos;
        private string _finalImagePath;
        private string _lastUniversalFolderId;
        
        private DispatcherTimer _countdownTimer;
        private int _countdownValue;
        private Action _onCountdownComplete;
        private readonly CaptureSession _session = new CaptureSession();
        
        public PhotoBoothPage(GoogleDriveService driveService, string eventFolderId = null)
        {
            InitializeComponent();
            
            _driveService = driveService;
            _eventFolderId = eventFolderId;
            _capturedPhotos = new List<Mat>();
            
            if (!string.IsNullOrEmpty(_eventFolderId))
            {
                _eventName = GetEventNameById(_eventFolderId);
                txtEventName.Text = _eventName;
            }
            
            // Инициализация таймеров
            _previewTimer = new DispatcherTimer
            {
                Interval = PreviewFrameRate.RefreshInterval(SettingsWindow.AppSettings.PreviewFps)
            };
            _previewTimer.Tick += PreviewTimer_Tick;
            
            _countdownTimer = new DispatcherTimer
            {
                Interval = TimeSpan.FromSeconds(1)
            };
            _countdownTimer.Tick += CountdownTimer_Tick;
            
            Loaded += PhotoBoothPage_Loaded;
            Unloaded += PhotoBoothPage_Unloaded;
        }
        
        private string GetEventNameById(string eventId)
        {
            try
            {
                var events = _driveService.ListEvents();
                foreach (var evt in events)
                {
                    if (evt.Value == eventId)
                    {
                        return evt.Key;
                    }
                }
            }
            catch { }
            
            return "Неизвестное событие";
        }
        
        private async void PhotoBoothPage_Loaded(object sender, RoutedEventArgs e)
        {
            await _previewStopTask;
            if (IsLoaded) StartPreview();
        }
        
        private void PhotoBoothPage_Unloaded(object sender, RoutedEventArgs e)
        {
            CancelCapture();
            StopPreview();
            
            // Освобождаем ресурсы
            if (_capturedPhotos != null)
            {
                foreach (var photo in _capturedPhotos)
                {
                    photo?.Dispose();
                }
                _capturedPhotos.Clear();
            }
        }
        
        private void StartPreview()
        {
            if (_capture != null) return;
            try
            {
                _capture = new VideoCapture(SettingsWindow.AppSettings.CameraIndex, VideoCaptureAPIs.DSHOW);
                if (!_capture.IsOpened())
                    throw new InvalidOperationException("Не удалось открыть камеру. Проверьте настройки.");

                CameraConfiguration.ConfigurePhoto(_capture);
                _previewTimer.Interval = PreviewFrameRate.RefreshInterval(SettingsWindow.AppSettings.PreviewFps);
                _captureCts = new System.Threading.CancellationTokenSource();
                var camera = _capture;
                var token = _captureCts.Token;
                _previewRunning = true;
                _previewFailure = null;
                btnStart.IsEnabled = false;
                _captureTask = Task.Run(() => CaptureLoop(camera, token));
                _previewTimer.Start();
                ShowStatus("Запуск камеры", "Подготовка предпросмотра...");
            }
            catch (Exception ex)
            {
                StopPreview();
                ShowError($"Ошибка при запуске предпросмотра: {ex.Message}");
            }
        }

        private void StopPreview()
        {
            _previewRunning = false;
            _previewTimer.Stop();
            if (_capture == null) return;
            var camera = _capture;
            var source = _captureCts;
            var captureTask = _captureTask;
            source?.Cancel();
            _capture = null;
            _captureCts = null;
            _captureTask = null;
            _previewStopTask = ReleaseCameraAsync();

            async Task ReleaseCameraAsync()
            {
                try { if (captureTask != null) await captureTask; }
                finally
                {
                    camera.Dispose();
                    source?.Dispose();
                    lock (_frameLock) { _latestFrame?.Dispose(); _latestFrame = null; }
                    _previewFrames.Clear();
                }
            }
        }

        private void CaptureLoop(VideoCapture camera, System.Threading.CancellationToken token)
        {
            using var frame = new Mat();
            while (!token.IsCancellationRequested)
            {
                try
                {
                    if (!camera.Read(frame) || frame.Empty())
                    {
                        if (token.WaitHandle.WaitOne(10)) break;
                        continue;
                    }
                    ApplyRotation(frame);
                    if (SettingsWindow.AppSettings.MirrorMode) Cv2.Flip(frame, frame, FlipMode.Y);
                    lock (_frameLock)
                    {
                        _latestFrame?.Dispose();
                        _latestFrame = frame.Clone();
                        _latestFrameTime = Stopwatch.GetTimestamp();
                    }
                    _previewFrames.PublishPhoto(frame, SettingsWindow.AppSettings.PhotoProcessingMode);
                }
                catch (Exception ex)
                {
                    if (!token.IsCancellationRequested)
                        System.Threading.Interlocked.Exchange(ref _previewFailure, ex.Message);
                    break;
                }
            }
        }

        private void PreviewTimer_Tick(object sender, EventArgs e)
        {
            if (!_previewRunning) return;
            var failure = System.Threading.Interlocked.Exchange(ref _previewFailure, null);
            if (failure != null)
            {
                CancelCapture();
                StopPreview();
                btnStart.Visibility = Visibility.Visible;
                ShowStatus("Камера недоступна", failure);
                return;
            }
            var preview = _previewFrames.TakeLatest();
            if (preview == null) return;
            imgPreview.Source = preview;
            if (!btnStart.IsEnabled)
            {
                btnStart.IsEnabled = true;
                if (!_session.IsActive && _finalImagePath == null)
                    ShowStatus("Готов к съемке", "Нажмите 'Начать', чтобы сделать фотографии");
            }
        }

        private void ApplyRotation(Mat frame)
        {
            OpenCvSharp.RotateFlags? rotateMode = null;
            
            switch (SettingsWindow.AppSettings.RotationMode)
            {
                case "90° вправо (вертикально)":
                    rotateMode = OpenCvSharp.RotateFlags.Rotate90Clockwise;
                    break;
                case "90° влево (вертикально)":
                    rotateMode = OpenCvSharp.RotateFlags.Rotate90Counterclockwise;
                    break;
                case "180°":
                    rotateMode = OpenCvSharp.RotateFlags.Rotate180;
                    break;
            }
            
            if (rotateMode.HasValue)
            {
                Cv2.Rotate(frame, frame, rotateMode.Value);
            }
        }
        
        private void StartCountdown(int seconds, Action onComplete)
        {
            _countdownValue = seconds;
            txtCountdown.Text = _countdownValue.ToString();
            txtCountdown.Visibility = Visibility.Visible;
            
            // Устанавливаем делегат для обратного вызова по завершении отсчета
            _onCountdownComplete = onComplete;
            
            // Запускаем таймер обратного отсчета
            _countdownTimer.Start();
        }
        
        private void BtnStart_Click(object sender, RoutedEventArgs e)
        {
            if (_session.IsActive) return;
            if (!_previewRunning || _capture == null || !_capture.IsOpened())
            {
                ShowError("Камера недоступна. Проверьте подключение и настройки.");
                return;
            }
            _session.Start();
            _finalImagePath = null;
            _lastUniversalFolderId = null;
            // Убираем проверку на выбор события
            // Очищаем предыдущие фотографии
            foreach (var photo in _capturedPhotos)
            {
                photo?.Dispose();
            }
            _capturedPhotos.Clear();
            
            // Сбрасываем индекс текущей фотографии
            _currentPhotoIndex = 0;
            
            // Скрываем результат, если он был показан
            imgResult.Visibility = Visibility.Collapsed;
            imgQrCode.Visibility = Visibility.Collapsed;
            txtQrCodeUrl.Visibility = Visibility.Collapsed;
            
            // Показываем превью
            imgPreview.Visibility = Visibility.Visible;
            
            // Обновляем интерфейс
            btnStart.Visibility = Visibility.Collapsed;
            btnReset.Visibility = Visibility.Visible;
            btnShare.Visibility = Visibility.Collapsed;
            btnPrint.Visibility = Visibility.Collapsed;
            
            ShowStatus("Подготовка к съемке", "Позируйте для фотографии");
            
            // Запускаем процесс съемки
            StartPhotoProcess();
        }
        
        private void StartPhotoProcess()
        {
            if (!_session.IsActive) return;
            // Запускаем отсчет
            StartCountdown(SettingsWindow.AppSettings.PhotoCountdownTime, CapturePhoto);
        }
        
        private async void CapturePhoto()
        {
            if (!_session.IsActive || !_previewRunning || _capture == null) return;
            var token = _session.Token;
            try
            {
                // The capture worker alone reads the camera. Photos keep its full resolution.
                Mat snapshot;
                lock (_frameLock)
                {
                    snapshot = _latestFrame != null && Stopwatch.GetElapsedTime(_latestFrameTime).TotalSeconds < 3
                        ? _latestFrame.Clone() : null;
                }
                if (snapshot == null || snapshot.Empty())
                {
                    snapshot?.Dispose();
                    throw new InvalidOperationException("Камера ещё не передала кадр. Повторите съемку.");
                }
                _capturedPhotos.Add(snapshot);
                _currentPhotoIndex++;
                ShowStatus($"Фото {_currentPhotoIndex} из {SettingsWindow.AppSettings.PhotoCount}", "Фотография сделана!");
                await Task.Delay(1000, token);
                token.ThrowIfCancellationRequested();
                if (_currentPhotoIndex < SettingsWindow.AppSettings.PhotoCount)
                {
                    ShowStatus($"Подготовка к фото {_currentPhotoIndex + 1}", "Позируйте для следующей фотографии");
                    StartPhotoProcess();
                }
                else
                {
                    ShowStatus("Обработка фотографий", "Пожалуйста, подождите...");
                    ProcessPhotos();
                    _session.Cancel();
                }
            }
            catch (OperationCanceledException) { }
            catch (Exception ex)
            {
                BtnReset_Click(null, null);
                ShowError($"Ошибка при съемке: {ex.Message}");
            }
        }

        private void BtnReset_Click(object sender, RoutedEventArgs e)
        {
            CancelCapture();
            _finalImagePath = null;
            _lastUniversalFolderId = null;
            imgResult.Source = null;
            imgQrCode.Source = null;
            // Сбрасываем состояние
            _currentPhotoIndex = 0;
            
            foreach (var photo in _capturedPhotos)
            {
                photo?.Dispose();
            }
            _capturedPhotos.Clear();
            
            // Обновляем интерфейс
            imgResult.Visibility = Visibility.Collapsed;
            imgQrCode.Visibility = Visibility.Collapsed;
            txtQrCodeUrl.Visibility = Visibility.Collapsed;
            imgPreview.Visibility = Visibility.Visible;
            
            btnStart.Visibility = Visibility.Visible;
            btnReset.Visibility = Visibility.Collapsed;
            btnShare.Visibility = Visibility.Collapsed;
            btnPrint.Visibility = Visibility.Collapsed;
            
            ShowStatus("Готов к съемке", "Нажмите 'Начать', чтобы сделать фотографии");
        }
        
        private void CancelCapture()
        {
            _countdownTimer.Stop();
            _onCountdownComplete = null;
            txtCountdown.Visibility = Visibility.Collapsed;
            _session.Cancel();
        }

        public void SuspendCamera()
        {
            if (_session.IsActive) BtnReset_Click(null, null);
            StopPreview();
            foreach (var photo in _capturedPhotos) photo?.Dispose();
            _capturedPhotos.Clear();
        }

        public async Task SuspendCameraAsync()
        {
            SuspendCamera();
            await _previewStopTask;
        }

        public void ResumeCamera() => StartPreview();

        private async void BtnShare_Click(object sender, RoutedEventArgs e)
        {
            if (string.IsNullOrEmpty(_finalImagePath) || !File.Exists(_finalImagePath))
            {
                ShowError("Файл коллажа не найден.");
                return;
            }
            
            string imagePath = _finalImagePath;
            try
            {
                ShowStatus("Загрузка фото", "Пожалуйста, подождите...");
                
                // Отключаем кнопки на время загрузки
                btnReset.IsEnabled = false;
                btnShare.IsEnabled = false;
                btnPrint.IsEnabled = false;
                
                // Загружаем фото в Google Drive
                string folderName = $"PhotoBooth_{System.DateTime.Now:yyyyMMdd_HHmmss}";
                var result = await _driveService.UploadPhotoAsync(imagePath, folderName, _eventFolderId, false, _lastUniversalFolderId);
                using var qrCode = result.QrCode;
                if (!IsLoaded || _finalImagePath != imagePath) return;
                
                // Сохраняем ID папки для возможного повторного использования
                _lastUniversalFolderId = result.FolderId;
                
                // Конвертируем QR-код в формат для отображения
                BitmapImage qrImage = new BitmapImage();
                using (MemoryStream ms = new MemoryStream())
                {
                    result.QrCode.Save(ms, System.Drawing.Imaging.ImageFormat.Png);
                    ms.Position = 0;
                    qrImage.BeginInit();
                    qrImage.CacheOption = BitmapCacheOption.OnLoad;
                    qrImage.StreamSource = ms;
                    qrImage.EndInit();
                }
                
                // Отображаем только QR-код без ссылки
                imgQrCode.Source = qrImage;
                imgQrCode.Visibility = Visibility.Visible;
                
                // Скрываем текстовое поле ссылки
                txtQrCodeUrl.Visibility = Visibility.Collapsed;
                
                ShowStatus("Фото загружено", "Отсканируйте QR-код для доступа к фотографии");
            }
            catch (Exception ex)
            {
                ShowError($"Ошибка при загрузке фото: {ex.Message}");
                System.Diagnostics.Debug.WriteLine($"Ошибка в BtnShare_Click: {ex.Message}");
            }
            finally
            {
                // Включаем кнопки
                btnReset.IsEnabled = true;
                btnShare.IsEnabled = true;
                btnPrint.IsEnabled = true;
            }
        }
        
        private void BtnPrint_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                if (_finalImagePath == null || !File.Exists(_finalImagePath))
                {
                    MessageBox.Show("Нет изображения для печати.", "Ошибка", MessageBoxButton.OK, MessageBoxImage.Error);
                    return;
                }

                // Печать без диалогового окна, используя сохраненные настройки
                DirectPrint(_finalImagePath);
            }
            catch (Exception ex)
            {
                MessageBox.Show($"Ошибка при печати: {ex.Message}", "Ошибка", MessageBoxButton.OK, MessageBoxImage.Error);
            }
        }
        
        private void DirectPrint(string imagePath)
        {
            try
            {
                // Проверяем, выбран ли принтер в настройках
                if (string.IsNullOrEmpty(SettingsWindow.AppSettings.SelectedPrinter))
                {
                    MessageBox.Show("В настройках не выбран принтер. Пожалуйста, настройте принтер в настройках приложения.", 
                                   "Предупреждение", MessageBoxButton.OK, MessageBoxImage.Warning);
                    return;
                }
                
                // Создаем объект печати
                System.Windows.Controls.PrintDialog printDialog = new System.Windows.Controls.PrintDialog();
                
                // Устанавливаем принтер из настроек
                printDialog.PrintQueue = new System.Printing.PrintQueue(new System.Printing.PrintServer(), SettingsWindow.AppSettings.SelectedPrinter);
                
                // Загружаем изображение
                BitmapImage bitmapImage = new BitmapImage(new Uri(imagePath, UriKind.Absolute));
                System.Windows.Controls.Image printImage = new System.Windows.Controls.Image();
                printImage.Source = bitmapImage;
                
                // Настраиваем режим обработки печати из настроек
                switch (SettingsWindow.AppSettings.PrintProcessingMode)
                {
                    case ImageProcessingMode.Stretch:
                        printImage.Stretch = Stretch.Fill;
                        break;
                    case ImageProcessingMode.Crop:
                        printImage.Stretch = Stretch.UniformToFill;
                        break;
                    case ImageProcessingMode.Scale:
                        printImage.Stretch = Stretch.Uniform;
                        break;
                }
                
                // Настраиваем размер печати по выбранным настройкам
                double widthCm = SettingsWindow.AppSettings.PrintWidth;
                double heightCm = SettingsWindow.AppSettings.PrintHeight;
                // Применяем ориентацию с принудительным выбором
                var orientationSetting = SettingsWindow.AppSettings.PrintOrientation;
                bool isLandscape = false;
                
                // Для форматов PR всегда используем портретную ориентацию
                string paperPreset = SettingsWindow.AppSettings.PaperPreset;
                if (paperPreset != null && paperPreset.StartsWith("PR "))
                {
                    // PR форматы всегда в портретной ориентации (высота > ширины)
                    isLandscape = false;
                    System.Diagnostics.Debug.WriteLine("Используется портретная ориентация для PR формата");
                }
                else
                {
                    // Явное применение выбранной ориентации
                    if (orientationSetting == "Альбом") 
                    {
                        isLandscape = true;
                        System.Diagnostics.Debug.WriteLine("Используется альбомная ориентация по настройкам пользователя");
                    }
                    else if (orientationSetting == "Портрет") 
                    {
                        isLandscape = false;
                        System.Diagnostics.Debug.WriteLine("Используется портретная ориентация по настройкам пользователя");
                    }
                    else // Авто
                    {
                        // Определяем ориентацию по соотношению сторон изображения
                        isLandscape = bitmapImage.PixelWidth > bitmapImage.PixelHeight;
                        System.Diagnostics.Debug.WriteLine($"Автоматически выбрана {(isLandscape ? "альбомная" : "портретная")} ориентация по размерам изображения {bitmapImage.PixelWidth}x{bitmapImage.PixelHeight}");
                    }
                }
                // Установка размера страницы с учётом специфичных форматов и ориентации
                if (paperPreset == "PR 4x6")
                {
                    // Используем стандартный размер 4x6 для PR фотопечати
                    printDialog.PrintTicket.PageMediaSize = new System.Printing.PageMediaSize(
                        System.Printing.PageMediaSizeName.NorthAmerica4x6);
                    
                    // Устанавливаем дополнительные параметры для PR 4x6
                    printDialog.PrintTicket.OutputColor = System.Printing.OutputColor.Color;
                    printDialog.PrintTicket.InputBin = System.Printing.InputBin.AutoSelect;
                    
                    // Отладочная информация для проверки размеров
                    var pageMediaSize = printDialog.PrintTicket.PageMediaSize;
                    System.Diagnostics.Debug.WriteLine($"Установлен формат PR 4x6: ширина={pageMediaSize.Width/100.0} дюймов, высота={pageMediaSize.Height/100.0} дюймов");
                }
                else if (paperPreset == "PR 3.5x5")
                {
                    // Для 3.5x5 используем точные размеры в пикселях
                    double width = 3.5 * 96; // 3.5 дюйма в пикселях
                    double height = 5 * 96;  // 5 дюймов в пикселях
                    
                    printDialog.PrintTicket.PageMediaSize = new System.Printing.PageMediaSize(width, height);
                    System.Diagnostics.Debug.WriteLine($"Установлен формат PR 3.5x5: ширина={width/96.0} дюймов, высота={height/96.0} дюймов");
                }
                else if (paperPreset == "PR 4x6 x 2")
                {
                    // Для 4x6x2 используем точные размеры в пикселях
                    double width = 4 * 96;      // 4 дюйма в пикселях
                    double height = 12 * 96;    // 12 дюймов в пикселях (6*2)
                    
                    printDialog.PrintTicket.PageMediaSize = new System.Printing.PageMediaSize(width, height);
                    System.Diagnostics.Debug.WriteLine($"Установлен формат PR 4x6 x 2: ширина={width/96.0} дюймов, высота={height/96.0} дюймов");
                }
                else
                {
                    // Для других форматов учитываем выбранную ориентацию
                    // Если ландшафт, то ширина > высоты, иначе высота > ширины
                    double width, height;
                    
                    if (isLandscape)
                    {
                        width = ConvertCmToPixels(Math.Max(widthCm, heightCm));
                        height = ConvertCmToPixels(Math.Min(widthCm, heightCm));
                    }
                    else
                    {
                        width = ConvertCmToPixels(Math.Min(widthCm, heightCm));
                        height = ConvertCmToPixels(Math.Max(widthCm, heightCm));
                    }
                    
                    printDialog.PrintTicket.PageMediaSize = new System.Printing.PageMediaSize(width, height);
                    System.Diagnostics.Debug.WriteLine($"Установлен пользовательский формат: ширина={width/96.0} см, высота={height/96.0} см, ориентация={orientationSetting}");
                }
                // Ориентация страницы в PrintTicket
                printDialog.PrintTicket.PageOrientation = isLandscape
                    ? System.Printing.PageOrientation.Landscape
                    : System.Printing.PageOrientation.Portrait;
                // Разрешение печати (DPI)
                int dpi = SettingsWindow.AppSettings.PrintDpi > 0 ? SettingsWindow.AppSettings.PrintDpi : 300;
                printDialog.PrintTicket.PageResolution = new System.Printing.PageResolution(dpi, dpi);

                // Печать без полей, если пользователь включил растягивание на всю площадь
                if (SettingsWindow.AppSettings.PrintStretchFull)
                {
                    try
                    {
                        printDialog.PrintTicket.PageBorderless = System.Printing.PageBorderless.Borderless;
                    }
                    catch { /* Некоторые драйверы могут не поддерживать PageBorderless */ }
                }
                
                // Количество копий убрано из пользовательских настроек — по умолчанию 1
                printDialog.PrintTicket.CopyCount = 1;
                
                // Подгоняем размеры визуала под страницу
                var capabilities = printDialog.PrintQueue.GetPrintCapabilities(printDialog.PrintTicket);
                double pageW = capabilities?.OrientedPageMediaWidth ?? printDialog.PrintableAreaWidth;
                double pageH = capabilities?.OrientedPageMediaHeight ?? printDialog.PrintableAreaHeight;
                double originX = capabilities?.PageImageableArea?.OriginWidth ?? 0;
                double originY = capabilities?.PageImageableArea?.OriginHeight ?? 0;

                if (SettingsWindow.AppSettings.PrintStretchFull)
                {
                    printImage.Stretch = Stretch.Fill;
                    // Размещаем изображение с учётом не печатаемых полей, чтобы занять всю страницу
                    printImage.Width = pageW;
                    printImage.Height = pageH;
                    printImage.Measure(new System.Windows.Size(pageW, pageH));
                    printImage.Arrange(new System.Windows.Rect(-originX, -originY, pageW, pageH));
                }
                else
                {
                    // По умолчанию — в пределах printable area
                    printImage.Measure(new System.Windows.Size(printDialog.PrintableAreaWidth, printDialog.PrintableAreaHeight));
                    printImage.Arrange(new System.Windows.Rect(0, 0, printDialog.PrintableAreaWidth, printDialog.PrintableAreaHeight));
                }

                printDialog.PrintVisual(printImage, "Печать фотографии");
                
                ShowStatus("Печать", "Задание отправлено на печать");
            }
            catch (Exception ex)
            {
                throw new Exception($"Ошибка при печати: {ex.Message}", ex);
            }
        }
        
        private void PrintImage(System.Windows.Controls.PrintDialog printDialog, string imagePath)
        {
            try
            {
                // Загружаем изображение
                BitmapImage bitmap = new BitmapImage(new Uri(imagePath));
                
                // Определяем ориентацию изображения
                bool isImageVertical = bitmap.PixelHeight > bitmap.PixelWidth;
                
                // Получаем размеры страницы принтера
                double printWidth = SettingsWindow.AppSettings.PrintWidth;
                double printHeight = SettingsWindow.AppSettings.PrintHeight;
                
                // Создаем контейнер для изображения с учетом ориентации
                System.Windows.Controls.Canvas canvas = new System.Windows.Controls.Canvas();
                
                // Задаем размеры для холста в зависимости от ориентации изображения
                if (isImageVertical)
                {
                    // Если изображение вертикальное, используем вертикальную ориентацию бумаги
                    canvas.Width = ConvertCmToPixels(Math.Min(printWidth, printHeight));
                    canvas.Height = ConvertCmToPixels(Math.Max(printWidth, printHeight));
                }
                else
                {
                    // Если изображение горизонтальное, используем горизонтальную ориентацию бумаги
                    canvas.Width = ConvertCmToPixels(Math.Max(printWidth, printHeight));
                    canvas.Height = ConvertCmToPixels(Math.Min(printWidth, printHeight));
                }
                
                canvas.Background = System.Windows.Media.Brushes.White;
                
                // Создаем изображение для печати
                System.Windows.Controls.Image printImage = new System.Windows.Controls.Image();
                printImage.Source = bitmap;
                printImage.Width = canvas.Width;
                printImage.Height = canvas.Height;
                printImage.Stretch = Stretch.Uniform;
                
                // Добавляем изображение на холст
                canvas.Children.Add(printImage);
                
                // Печать
                printDialog.PrintVisual(canvas, "PhotoboothPro - Печать");
            }
            catch (Exception ex)
            {
                ShowError($"Ошибка при подготовке изображения для печати: {ex.Message}");
            }
        }
        
        private double ConvertCmToPixels(double cm)
        {
            // Разрешение экрана приблизительно 96 DPI
            const double INCH_TO_CM = 2.54;
            const double DPI = 96;
            return cm * DPI / INCH_TO_CM;
        }
        
        private void ShowStatus(string status, string info)
        {
            txtStatus.Text = status;
            txtInfo.Text = info;
        }
        
        private void ShowError(string message)
        {
            ShowStatus("Ошибка", message);
            MessageBox.Show(message, "Ошибка", MessageBoxButton.OK, MessageBoxImage.Error);
        }
        
        private void CountdownTimer_Tick(object sender, EventArgs e)
        {
            if (!_session.IsActive || !_countdownTimer.IsEnabled) return;
            _countdownValue--;
            
            if (_countdownValue > 0)
            {
                txtCountdown.Text = _countdownValue.ToString();
            }
            else
            {
                _countdownTimer.Stop();
                txtCountdown.Visibility = Visibility.Collapsed;
                
                // Делаем снимок после завершения отсчета
                var onComplete = _onCountdownComplete;
                _onCountdownComplete = null;
                onComplete?.Invoke();
            }
        }
        
        private void UpdateShareButtonVisibility()
        {
            // Показываем кнопку "Поделиться" только если есть интернет
            btnShare.Visibility = _driveService.IsOnline ? Visibility.Visible : Visibility.Collapsed;
        }
        
        private Mat CreateCollage()
        {
            Mat result = null;
            try
            {
                if (_capturedPhotos.Count == 0) throw new InvalidOperationException("Нет фотографий для коллажа.");
                // Создаем коллаж на основе шаблона, если он есть
                string frameTemplatePath = SettingsWindow.AppSettings.FrameTemplatePath;
                
                // Всегда используем фиксированные размеры: 1200x1800, независимо от ориентации
                int finalWidth = 1200;
                int finalHeight = 1800;
                
                if (!string.IsNullOrEmpty(frameTemplatePath) && File.Exists(frameTemplatePath))
                {
                    // Загружаем шаблон
                    result = Cv2.ImRead(frameTemplatePath);
                    Mat frameTemplate = result;
                    
                    // Масштабируем шаблон до нужного размера, если необходимо
                    if (frameTemplate.Width != finalWidth || frameTemplate.Height != finalHeight)
                    {
                        Cv2.Resize(frameTemplate, frameTemplate, new OpenCvSharp.Size(finalWidth, finalHeight));
                    }
                    
                    // Стандартный подход - фото поверх рамки
                    result = frameTemplate;
                    
                    // Вставляем фотографии в позиции на шаблоне
                    var positions = SettingsWindow.AppSettings.PhotoPositions;
                    if (positions == null || positions.Count == 0)
                        throw new InvalidOperationException("Настройте области фотографий для выбранного шаблона.");
                    
                    // Логируем информацию о позициях и фотографиях
                    System.Diagnostics.Debug.WriteLine($"Создание коллажа: найдено {positions.Count} позиций и {_capturedPhotos.Count} фотографий");
                    for (int i = 0; i < positions.Count; i++)
                    {
                        var pos = positions[i];
                        System.Diagnostics.Debug.WriteLine($"Позиция {i+1}: X={pos.X}, Y={pos.Y}, Width={pos.Width}, Height={pos.Height}");
                    }
                    
                    // Если позиций меньше, чем фотографий, используем только доступные позиции
                    int photoCount = Math.Min(_capturedPhotos.Count, positions.Count);
                    System.Diagnostics.Debug.WriteLine($"Будет размещено {photoCount} фотографий");
                    
                    // Вычисляем масштаб для преобразования координат из канвы в финальный размер
                    double scaleX = (double)finalWidth / frameTemplate.Width;
                    double scaleY = (double)finalHeight / frameTemplate.Height;
                    
                    System.Diagnostics.Debug.WriteLine($"Масштаб: scaleX={scaleX}, scaleY={scaleY}");
                    System.Diagnostics.Debug.WriteLine($"Размеры шаблона: {frameTemplate.Width}x{frameTemplate.Height}");
                    System.Diagnostics.Debug.WriteLine($"Финальные размеры: {finalWidth}x{finalHeight}");
                    
                    for (int i = 0; i < photoCount; i++)
                    {
                        var pos = positions[i];
                        if (pos == null || !double.IsFinite(pos.X) || !double.IsFinite(pos.Y) ||
                            !double.IsFinite(pos.Width) || !double.IsFinite(pos.Height) || pos.Width <= 0 || pos.Height <= 0)
                            throw new InvalidOperationException($"Некорректная область для фото {i + 1}.");
                        int x = (int)Math.Clamp(pos.X * scaleX, 0, result.Width - 1);
                        int y = (int)Math.Clamp(pos.Y * scaleY, 0, result.Height - 1);
                        int width = (int)Math.Clamp(pos.Width * scaleX, 1, result.Width - x);
                        int height = (int)Math.Clamp(pos.Height * scaleY, 1, result.Height - y);
                        using var processedPhoto = PhotoImageProcessor.Resize(_capturedPhotos[i], width, height, SettingsWindow.AppSettings.PhotoProcessingMode);
                        using var roi = new Mat(result, new Rect(x, y, width, height));
                        processedPhoto.CopyTo(roi);
                    }
                }
                else
                {
                    // Если шаблона нет, создаем простой коллаж из фотографий
                    // Создаем пустое изображение для коллажа с соблюдением пропорций
                    result = new Mat(finalHeight, finalWidth, MatType.CV_8UC3, Scalar.Black);
                    
                    // Определяем размер и расположение областей в зависимости от количества фотографий
                    int cols, rows;
                    int photoWidth, photoHeight;
                    int margin = 10; // Отступ между фотографиями в пикселях
                    
                    if (_capturedPhotos.Count == 1) {
                        cols = 1;
                        rows = 1;
                        photoWidth = finalWidth - 2 * margin;
                        photoHeight = finalHeight - 2 * margin;
                    }
                    else if (_capturedPhotos.Count == 2) {
                        cols = 1;
                        rows = 2;
                        photoWidth = finalWidth - 2 * margin;
                        photoHeight = (finalHeight - 3 * margin) / 2;
                    }
                    else if (_capturedPhotos.Count == 3) {
                        // Для 3 фотографий: 2 сверху, 1 по центру снизу
                        cols = 2;
                        rows = 2;
                        photoWidth = (finalWidth - 3 * margin) / 2;
                        photoHeight = (finalHeight - 3 * margin) / 2;
                    }
                    else { // 4 и более фотографий
                        cols = 2;
                        rows = 2;
                        photoWidth = (finalWidth - 3 * margin) / 2;
                        photoHeight = (finalHeight - 3 * margin) / 2;
                    }
                    
                    // Добавляем фотографии в коллаж
                    int maxPhotos = Math.Min(_capturedPhotos.Count, cols * rows);
                    for (int i = 0; i < maxPhotos; i++) {
                        // Дополнительная проверка на выход за границы массива
                        if (i >= _capturedPhotos.Count) break;
                        
                        int row, col;
                        
                        if (_capturedPhotos.Count == 3 && i == 2) {
                            // Для третьей фотографии при трех фото - помещаем по центру внизу
                            row = 1;
                            col = 0;
                            // Для центрирования используем более широкое фото
                            var centerPhotoWidth = finalWidth - 2 * margin;
                            
                            var photo = _capturedPhotos[i].Clone();
                            
                            // Масштабируем фото до нужного размера
                            Mat processedPhoto = PhotoImageProcessor.Resize(photo, centerPhotoWidth, photoHeight, SettingsWindow.AppSettings.PhotoProcessingMode);
                            photo.Dispose();
                            
                            using var centerRoi = new Mat(result, new OpenCvSharp.Rect(
                                margin, // центрируем по горизонтали
                                (rows - 1) * photoHeight + rows * margin,
                                centerPhotoWidth, 
                                photoHeight));
                            
                            processedPhoto.CopyTo(centerRoi);
                            processedPhoto.Dispose();
                            continue;
                        }
                        else {
                            // Для обычного расположения
                            row = i / cols;
                            col = i % cols;
                        }
                        
                        var regularPhoto = _capturedPhotos[i].Clone();
                        
                        // Масштабируем фото до нужного размера
                        Mat processedRegularPhoto = PhotoImageProcessor.Resize(regularPhoto, photoWidth, photoHeight, SettingsWindow.AppSettings.PhotoProcessingMode);
                        regularPhoto.Dispose();
                        
                        using var resultRoi = new Mat(result, new OpenCvSharp.Rect(
                            col * photoWidth + (col + 1) * margin, 
                            row * photoHeight + (row + 1) * margin, 
                            photoWidth, 
                            photoHeight));
                        
                        processedRegularPhoto.CopyTo(resultRoi);
                        processedRegularPhoto.Dispose();
                    }
                }
                
                // Добавляем текстовые элементы из настроек
                var textElements = SettingsWindow.AppSettings.TextElements;
                if (textElements != null && textElements.Count > 0)
                {
                    System.Diagnostics.Debug.WriteLine($"Добавление {textElements.Count} текстовых элементов на коллаж");
                    
                    foreach (var textElem in textElements)
                    {
                        // Пропускаем отключенные элементы
                        if (!textElem.Enabled) continue;
                        
                        // Формируем текст для отображения
                        string textToDisplay = "";
                        
                        switch (textElem.Type)
                        {
                            case TextElementType.DateTime:
                                textToDisplay = System.DateTime.Now.ToString("dd.MM.yyyy HH:mm");
                                break;
                                
                            case TextElementType.EventName:
                                if (!string.IsNullOrEmpty(_eventName))
                                {
                                    textToDisplay = _eventName;
                                }
                                break;
                                
                            case TextElementType.Custom:
                                textToDisplay = textElem.Text;
                                break;
                        }
                        
                        // Добавляем текст только если он не пустой
                        if (!string.IsNullOrEmpty(textToDisplay))
                        {
                            // Парсим цвет текста (по умолчанию черный)
                            Scalar textColor = Scalar.Black;
                            if (!string.IsNullOrEmpty(textElem.FontColor) && textElem.FontColor.StartsWith("#"))
                            {
                                try
                                {
                                    var color = System.Windows.Media.ColorConverter.ConvertFromString(textElem.FontColor) as System.Windows.Media.Color?;
                                    if (color.HasValue)
                                    {
                                        textColor = new Scalar(color.Value.B, color.Value.G, color.Value.R); // BGR в OpenCV
                                    }
                                }
                                catch
                                {
                                    // В случае ошибки используем черный цвет
                                }
                            }
                            
                            // Отрисовываем текст на коллаже с использованием настраиваемых шрифтов
                            DrawTextWithCustomFont(
                                result,
                                textToDisplay,
                                textElem,
                                textColor
                            );
                        }
                    }
                }
                else
                {
                    // Для обратной совместимости добавляем стандартные надписи, если нет настроенных элементов
                    System.Diagnostics.Debug.WriteLine("Нет настроенных текстовых элементов, добавляем стандартные надписи");
                    
                    // Добавляем дату и название события
                    string dateTime = System.DateTime.Now.ToString("dd.MM.yyyy HH:mm");
                    Cv2.PutText(result, dateTime, new OpenCvSharp.Point(20, result.Height - 20), 
                                HersheyFonts.HersheyComplexSmall, 1, Scalar.Black, 2);
                    
                    if (!string.IsNullOrEmpty(_eventName))
                    {
                        Cv2.PutText(result, _eventName, new OpenCvSharp.Point(20, 40), 
                                    HersheyFonts.HersheyComplexSmall, 1, Scalar.Black, 2);
                    }
                }
                
                // Сохраняем результат
                return result;
            }
            catch
            {
                result?.Dispose();
                throw;
            }
        }
        
        /// <summary>
        /// Отрисовывает текст на изображении с учетом настроек шрифта
        /// </summary>
        private void DrawTextWithCustomFont(Mat image, string text, TextElement textElem, Scalar color)
        {
            try
            {
                // Создаем временное изображение с прозрачностью для наложения текста
                using (var bitmap = new System.Drawing.Bitmap(image.Width, image.Height))
                {
                    using (var graphics = System.Drawing.Graphics.FromImage(bitmap))
                    {
                        // Настраиваем качество отрисовки
                        graphics.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
                        graphics.TextRenderingHint = System.Drawing.Text.TextRenderingHint.AntiAliasGridFit;
                        
                        // Определяем стиль шрифта
                        System.Drawing.FontStyle fontStyle = System.Drawing.FontStyle.Regular;
                        if (textElem.IsBold) fontStyle |= System.Drawing.FontStyle.Bold;
                        if (textElem.IsItalic) fontStyle |= System.Drawing.FontStyle.Italic;
                        if (textElem.IsUnderline) fontStyle |= System.Drawing.FontStyle.Underline;
                        
                        // Создаем шрифт с указанными параметрами
                        using (var font = new System.Drawing.Font(
                            textElem.FontFamily, 
                            (float)(14 * textElem.FontSize), // Базовый размер 14px умножаем на масштаб
                            fontStyle, 
                            System.Drawing.GraphicsUnit.Pixel))
                        {
                            // Преобразуем Scalar (BGR) в Color (RGB)
                            var drawColor = System.Drawing.Color.FromArgb(
                                255, // Альфа-канал (непрозрачность)
                                (int)color[2], // Красный (R из BGR)
                                (int)color[1], // Зеленый (G из BGR)
                                (int)color[0]  // Синий (B из BGR)
                            );
                            
                            // Создаем кисть для текста
                            using (var brush = new System.Drawing.SolidBrush(drawColor))
                            {
                                // Отрисовываем текст на точных координатах
                                graphics.DrawString(text, font, brush, (float)textElem.X, (float)textElem.Y);
                            }
                        }
                    }
                    
                    // Конвертируем Bitmap обратно в Mat и накладываем на оригинальное изображение
                    using (var ms = new MemoryStream())
                    {
                        bitmap.Save(ms, System.Drawing.Imaging.ImageFormat.Png);
                        ms.Position = 0;
                        byte[] imageData = ms.ToArray();
                        
                        using (var textOverlay = Mat.FromImageData(imageData, ImreadModes.Unchanged))
                        {
                            // Учитываем возможное различие в каналах
                            if (textOverlay.Channels() == 4 && image.Channels() == 3)
                            {
                                // Обрабатываем прозрачность и накладываем текст
                                for (int y = 0; y < textOverlay.Height; y++)
                                {
                                    for (int x = 0; x < textOverlay.Width; x++)
                                    {
                                        var pixel = textOverlay.At<Vec4b>(y, x);
                                        if (pixel[3] > 0) // Если пиксель не полностью прозрачный
                                        {
                                            // Установить пиксель в исходном изображении
                                            var alpha = pixel[3] / 255.0;
                                            if (alpha > 0.5) // Пороговое значение для видимого текста
                                            {
                                                image.Set(y, x, new Vec3b(pixel[0], pixel[1], pixel[2]));
                                            }
                                        }
                                    }
                                }
                            }
                            else
                            {
                                // Прямое наложение, если формат каналов совпадает
                                var roi = new Mat(image, new OpenCvSharp.Rect(0, 0, textOverlay.Width, textOverlay.Height));
                                textOverlay.CopyTo(roi);
                            }
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"Ошибка при отрисовке текста: {ex.Message}");
                
                // Fallback - использовать стандартный метод
                Cv2.PutText(
                    image,
                    text,
                    new OpenCvSharp.Point(textElem.X, textElem.Y),
                    HersheyFonts.HersheySimplex,
                    textElem.FontSize,
                    color,
                    thickness: textElem.IsBold ? 2 : 1,
                    lineType: LineTypes.AntiAlias
                );
            }
        }
        
        private void ProcessPhotos()
        {
            using var finalImage = CreateCollage();
            SaveImageLocally(finalImage);
            imgPreview.Visibility = Visibility.Collapsed;
            imgResult.Source = BitmapSourceConverter.ToBitmapSource(finalImage);
            imgResult.Visibility = Visibility.Visible;
            ShowStatus("Коллаж готов", "Ваши фотографии готовы!");
            btnReset.Visibility = Visibility.Visible;
            UpdateShareButtonVisibility();
            btnPrint.Visibility = Visibility.Visible;
            UploadToGoogleDriveAsync(_finalImagePath);
        }
        
        private void SaveImageLocally(Mat finalImage)
        {
            string photosDir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyPictures), "PhotoBooth");
            Directory.CreateDirectory(photosDir);
            string filePath = Path.Combine(photosDir, $"PhotoBooth_{DateTime.Now:yyyyMMdd_HHmmss_fff}_{Guid.NewGuid():N}.jpg");
            if (!Cv2.ImWrite(filePath, finalImage)) throw new IOException("Не удалось сохранить коллаж.");
            _finalImagePath = filePath;
        }

        private async void UploadToGoogleDriveAsync(string imagePath)
        {
            try
            {
                if (_driveService == null || !_driveService.IsOnline) return;
                var result = await _driveService.UploadPhotoAsync(imagePath, Path.GetFileNameWithoutExtension(imagePath), _eventFolderId);
                using (result.QrCode)
                {
                    result.QrCode?.Save(Path.ChangeExtension(imagePath, null) + "_qr.png", System.Drawing.Imaging.ImageFormat.Png);
                }
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"Ошибка при загрузке фото на Google Drive: {ex.Message}");
            }
        }
    }
}
