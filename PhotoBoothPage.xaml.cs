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
        private IReadOnlyList<Rect> _previewAreas;
        private string _renderedLayout;
        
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
            return _driveService.GetCachedEventName(eventId) ?? "Неизвестное событие";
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

                _previewAreas = PhotoLayout.PhotoAreas(SettingsWindow.AppSettings, SettingsWindow.AppSettings.PhotoCount);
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
                if (_finalImagePath == null) ShowStatus("Запуск камеры", "Подготовка предпросмотра...");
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
                    var areas = _previewAreas ?? PhotoLayout.PhotoAreas(SettingsWindow.AppSettings, SettingsWindow.AppSettings.PhotoCount);
                    int slot = Math.Clamp(System.Threading.Volatile.Read(ref _currentPhotoIndex), 0, areas.Count - 1);
                    _previewFrames.PublishPhotoArea(frame, SettingsWindow.AppSettings.PhotoProcessingMode, areas[slot]);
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
            _renderedLayout = null;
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

        public async Task SuspendForSettingsAsync()
        {
            if (_session.IsActive) BtnReset_Click(null, null);
            StopPreview();
            await _previewStopTask;
        }

        private string CurrentLayoutSignature()
        {
            var size = PhotoLayout.OutputSize(SettingsWindow.AppSettings);
            return System.Text.Json.JsonSerializer.Serialize(new
            {
                Width = size.Width, Height = size.Height,
                SettingsWindow.AppSettings.PhotoProcessingMode,
                SettingsWindow.AppSettings.FrameTemplatePath,
                SettingsWindow.AppSettings.PhotoPositions,
                SettingsWindow.AppSettings.TextElements,
                SettingsWindow.AppSettings.PhotoLayoutWidth,
                SettingsWindow.AppSettings.PhotoLayoutHeight
            });
        }

        private void ApplySavedPhotoSettings()
        {
            if (string.IsNullOrEmpty(_finalImagePath)) return;
            if (_capturedPhotos.Count != SettingsWindow.AppSettings.PhotoCount)
            {
                BtnReset_Click(null, null);
                return;
            }
            if (_renderedLayout == CurrentLayoutSignature()) return;
            RenderPhotos(false);
            var size = PhotoLayout.OutputSize(SettingsWindow.AppSettings);
            ShowStatus("Результат обновлён", $"{size.Width} × {size.Height} px. Новые размер и обрезка применены к готовому фото");
        }

        public void ResumeAfterSettings(bool saved)
        {
            try { if (saved) ApplySavedPhotoSettings(); }
            catch (Exception ex) { ShowError($"Не удалось обновить готовое фото: {ex.Message}"); }
            finally { StartPreview(); }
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
                btnReset.IsEnabled = true;
                btnShare.IsEnabled = false;
                btnPrint.IsEnabled = true;
                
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
            PhotoPrinter.Print(imagePath, SettingsWindow.AppSettings);
            ShowStatus("Печать", "Задание отправлено на печать");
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
                var settings = SettingsWindow.AppSettings;
                var size = PhotoLayout.OutputSize(settings);
                var areas = PhotoLayout.PhotoAreas(settings, _capturedPhotos.Count);
                if (PhotoLayout.HasTemplate(settings))
                {
                    result = Cv2.ImRead(settings.FrameTemplatePath);
                    if (result.Empty()) throw new InvalidOperationException("Не удалось прочитать рамку.");
                    Cv2.Resize(result, result, size);
                }
                else result = new Mat(size.Height, size.Width, MatType.CV_8UC3, Scalar.Black);

                for (int i = 0; i < _capturedPhotos.Count; i++)
                {
                    var area = areas[i];
                    using var photo = PhotoImageProcessor.Resize(_capturedPhotos[i], area.Width, area.Height, settings.PhotoProcessingMode);
                    using var destination = new Mat(result, area);
                    photo.CopyTo(destination);
                }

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
                                PhotoLayout.OutputText(settings, textElem),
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
            RenderPhotos(true);
        }

        private void RenderPhotos(bool upload)
        {
            using var finalImage = CreateCollage();
            SaveImageLocally(finalImage);
            imgPreview.Visibility = Visibility.Collapsed;
            imgResult.Source = BitmapSourceConverter.ToBitmapSource(finalImage);
            imgResult.Visibility = Visibility.Visible;
            _lastUniversalFolderId = null;
            imgQrCode.Source = null;
            imgQrCode.Visibility = Visibility.Collapsed;
            txtQrCodeUrl.Visibility = Visibility.Collapsed;
            _renderedLayout = CurrentLayoutSignature();
            ShowStatus("Коллаж готов", "Ваши фотографии готовы!");
            btnReset.Visibility = Visibility.Visible;
            UpdateShareButtonVisibility();
            btnPrint.Visibility = Visibility.Visible;
            if (upload) UploadToGoogleDriveAsync(_finalImagePath);
        }
        
        private void SaveImageLocally(Mat finalImage)
        {
            string photosDir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyPictures), "PhotoBooth");
            Directory.CreateDirectory(photosDir);
            string filePath = Path.Combine(photosDir, $"PhotoBooth_{DateTime.Now:yyyyMMdd_HHmmss_fff}_{Guid.NewGuid():N}.jpg");
            if (!Cv2.ImWrite(filePath, finalImage)) throw new IOException("Не удалось сохранить коллаж.");
            LocalMediaCatalog.Remember(filePath, _eventFolderId);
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
