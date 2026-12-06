using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Navigation;
using System.Windows.Shapes;
using System.IO;
using OpenCvSharp;
using System.Runtime.InteropServices;

namespace UnifiedPhotoBooth
{
    public partial class MainWindow : System.Windows.Window
    {
        private GoogleDriveService _driveService;
        private Dictionary<string, string> _eventFolders;
        private WindowState _previousWindowState;
        private double _windowNormalWidth;
        private double _windowNormalHeight;
        private double _windowNormalLeft;
        private double _windowNormalTop;
        private bool _changingPage;
        private bool _closing;
        private bool _refreshingEvents;
        
        public MainWindow()
        {
            InitializeComponent();
            _driveService = new GoogleDriveService();
            _eventFolders = new Dictionary<string, string>();
            _previousWindowState = WindowState;
            
            // Загрузка списка событий (асинхронно после загрузки окна)
            Loaded += async (s, e) => await RefreshEventsAsync();
            
            // Добавляем обработчик изменения выбора события
            cbEvents.SelectionChanged += cbEvents_SelectionChanged;
            
            // Добавляем обработчик навигации для обновления галереи
            MainFrame.Navigated += MainFrame_Navigated;
            
            // По умолчанию открываем режим фотобудки
            NavigateTo(() => new PhotoBoothPage(_driveService));
            Closing += async (s, e) =>
            {
                if (_closing) return;
                e.Cancel = true;
                _closing = true;
                IsEnabled = false;
                await System.Windows.Threading.Dispatcher.Yield();
                await SuspendCurrentCameraAsync();
                if (WindowStyle == WindowStyle.None) ExitFullscreenMode();
                Close();
            };
        }

        private async Task SuspendCurrentCameraAsync(bool forSettings = false)
        {
            if (MainFrame.Content is PhotoBoothPage photo)
            {
                if (forSettings) await photo.SuspendForSettingsAsync();
                else await photo.SuspendCameraAsync();
            }
            if (MainFrame.Content is VideoBoothPage video) await video.SuspendCameraAsync();
        }

        private async void NavigateTo(Func<Page> createPage)
        {
            if (_changingPage || _closing) return;
            _changingPage = true;
            try
            {
                await SuspendCurrentCameraAsync();
                if (!_closing) MainFrame.Navigate(createPage());
            }
            catch (Exception ex)
            {
                MessageBox.Show($"Не удалось открыть страницу: {ex.Message}", "Ошибка", MessageBoxButton.OK, MessageBoxImage.Error);
            }
            finally { _changingPage = false; }
        }
        
        private async Task RefreshEventsAsync()
        {
            try
            {
                // Получаем список событий вне UI-потока
                var events = await Task.Run(() => _driveService.ListEvents());

                // Обновляем UI
                var selectedEvent = cbEvents.SelectedItem?.ToString();
                _refreshingEvents = true;
                cbEvents.Items.Clear();
                _eventFolders.Clear();
                if (events.Count > 0)
                {
                    cbEvents.Items.Add("Выберите событие");
                    foreach (var eventItem in events)
                    {
                        cbEvents.Items.Add(eventItem.Key);
                        _eventFolders[eventItem.Key] = eventItem.Value;
                    }
                    cbEvents.SelectedItem = selectedEvent != null && events.ContainsKey(selectedEvent) ? selectedEvent : "Выберите событие";
                }
                else
                {
                    cbEvents.Items.Add("Нет доступных событий");
                    cbEvents.SelectedIndex = 0;
                }
                _refreshingEvents = false;
                if (selectedEvent != null && selectedEvent != cbEvents.SelectedItem?.ToString())
                    cbEvents_SelectionChanged(null, null);
            }
            catch (Exception ex)
            {
                _refreshingEvents = false;
                MessageBox.Show($"Ошибка при загрузке списка событий: {ex.Message}", "Ошибка", MessageBoxButton.OK, MessageBoxImage.Error);
            }
        }
        
        private void cbEvents_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (_refreshingEvents || cbEvents.SelectedIndex < 0 || MainFrame.Content == null)
                return;

            var selectedEvent = cbEvents.SelectedItem.ToString();
            string eventFolderId = _eventFolders.ContainsKey(selectedEvent) ? _eventFolders[selectedEvent] : null;

            // Применяем выбранное событие к текущей странице
            if (MainFrame.Content is PhotoBoothPage photoPage)
            {
                NavigateTo(() => new PhotoBoothPage(_driveService, eventFolderId));
            }
            else if (MainFrame.Content is VideoBoothPage videoPage)
            {
                NavigateTo(() => new VideoBoothPage(_driveService, eventFolderId));
            }
        }
        
        private void MainFrame_Navigated(object sender, NavigationEventArgs e)
        {
            // Capture pages own native resources and must not be retained in the journal.
            if (e.Content is PhotoBoothPage || e.Content is VideoBoothPage)
                while (MainFrame.CanGoBack) MainFrame.RemoveBackEntry();
        }
        
        private void BtnPhotoMode_Click(object sender, RoutedEventArgs e)
        {
            var selectedEvent = cbEvents.SelectedIndex > 0 ? cbEvents.SelectedItem.ToString() : null;
            string eventFolderId = null;
            
            if (selectedEvent != null && _eventFolders.ContainsKey(selectedEvent))
            {
                eventFolderId = _eventFolders[selectedEvent];
            }
            
            NavigateTo(() => new PhotoBoothPage(_driveService, eventFolderId));
        }
        
        private void BtnVideoMode_Click(object sender, RoutedEventArgs e)
        {
            var selectedEvent = cbEvents.SelectedIndex > 0 ? cbEvents.SelectedItem.ToString() : null;
            string eventFolderId = null;
            
            if (selectedEvent != null && _eventFolders.ContainsKey(selectedEvent))
            {
                eventFolderId = _eventFolders[selectedEvent];
            }
            
            NavigateTo(() => new VideoBoothPage(_driveService, eventFolderId));
        }
        
        private async void BtnNewEvent_Click(object sender, RoutedEventArgs e)
        {
            InputDialog inputDialog = new InputDialog("Введите название события:", "Новое событие");
            if (inputDialog.ShowDialog() == true)
            {
                string newEventName = inputDialog.Answer.Trim();
                if (!string.IsNullOrEmpty(newEventName))
                {
                    try
                    {
                        // Создаем новое событие в фоновом потоке
                        string createdId = await Task.Run(() => _driveService.CreateEvent(newEventName));

                        // Мгновенно добавляем его в список без ожидания индексации Drive
                        if (cbEvents.Items.Count == 0 || cbEvents.Items[0]?.ToString() != "Выберите событие")
                        {
                            cbEvents.Items.Clear();
                            cbEvents.Items.Add("Выберите событие");
                        }
                        _eventFolders[newEventName] = createdId;
                        cbEvents.Items.Add(newEventName);
                        cbEvents.SelectedItem = newEventName;

                        // Фоновое обновление списка (синхронизация)
                        _ = RefreshEventsAsync();
                    }
                    catch (Exception ex)
                    {
                        MessageBox.Show($"Ошибка при создании события: {ex.Message}", "Ошибка", MessageBoxButton.OK, MessageBoxImage.Error);
                    }
                }
            }
        }
        
        private async void BtnSettings_Click(object sender, RoutedEventArgs e)
        {
            if (_changingPage || _closing) return;
            _changingPage = true;
            bool saved = false;
            try
            {
                await SuspendCurrentCameraAsync(forSettings: true);
                var settingsWindow = new SettingsWindow { Owner = this, WindowState = WindowState.Maximized, ResizeMode = ResizeMode.CanResize };
                saved = settingsWindow.ShowDialog() == true;
            }
            finally
            {
                _changingPage = false;
                if (!_closing)
                {
                    if (MainFrame.Content is PhotoBoothPage photo) photo.ResumeAfterSettings(saved);
                    if (MainFrame.Content is VideoBoothPage video) video.ResumeCamera();
                }
            }
        }
        
        private void BtnGallery_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                // Получаем ID выбранного события
                string eventFolderId = null;
                if (cbEvents.SelectedIndex > 0 && cbEvents.SelectedItem != null)
                {
                    string selectedEvent = cbEvents.SelectedItem.ToString();
                    if (_eventFolders.ContainsKey(selectedEvent))
                    {
                        eventFolderId = _eventFolders[selectedEvent];
                    }
                }
                
                NavigateTo(() => new GalleryPage(eventFolderId, _driveService));
            }
            catch (Exception ex)
            {
                MessageBox.Show($"Ошибка при открытии галереи: {ex.Message}", "Ошибка", 
                               MessageBoxButton.OK, MessageBoxImage.Error);
            }
        }
        
        private void BtnFullscreen_Click(object sender, RoutedEventArgs e)
        {
            ToggleFullscreen();
        }
        
        private void ToggleFullscreen()
        {
            if (WindowState == WindowState.Maximized && WindowStyle == WindowStyle.None)
            {
                ExitFullscreenMode();
            }
            else
            {
                EnterFullscreenMode();
            }
            
            UpdateFullscreenButtonIcon();
        }
        
        private void EnterFullscreenMode()
        {
            // Сохраняем текущее состояние окна
            _previousWindowState = WindowState;
            _windowNormalWidth = Width;
            _windowNormalHeight = Height;
            _windowNormalLeft = Left;
            _windowNormalTop = Top;

            // Скрываем панель задач
            var handle = new System.Windows.Interop.WindowInteropHelper(this).Handle;
            var taskbar = FindWindow("Shell_TrayWnd", null);
            ShowWindow(taskbar, 0); // SW_HIDE

            // Устанавливаем полноэкранный режим
            WindowStyle = WindowStyle.None;
            WindowState = WindowState.Maximized;
            Topmost = true;
        }
        
        private void ExitFullscreenMode()
        {
            // Показываем панель задач
            var taskbar = FindWindow("Shell_TrayWnd", null);
            ShowWindow(taskbar, 1); // SW_SHOW

            // Восстанавливаем предыдущее состояние
            WindowStyle = WindowStyle.SingleBorderWindow;
            WindowState = _previousWindowState;
            Width = _windowNormalWidth;
            Height = _windowNormalHeight;
            Left = _windowNormalLeft;
            Top = _windowNormalTop;
            Topmost = false;
        }
        
        private void UpdateFullscreenButtonIcon()
        {
            // Обновляем иконку кнопки полноэкранного режима
            if (WindowState == WindowState.Maximized && WindowStyle == WindowStyle.None)
            {
                // В полноэкранном режиме показываем иконку выхода из него
                btnFullscreen.Content = "Выйти";
                btnFullscreen.ToolTip = "Выйти из полноэкранного режима (F11)";
            }
            else
            {
                // В обычном режиме показываем иконку входа в полноэкранный режим
                btnFullscreen.Content = "Полный экран";
                btnFullscreen.ToolTip = "Полноэкранный режим (F11)";
            }
        }
        
        protected override void OnKeyDown(KeyEventArgs e)
        {
            base.OnKeyDown(e);
            
            // Обработка нажатия клавиши F11 для переключения полноэкранного режима
            if (e.Key == Key.F11)
            {
                ToggleFullscreen();
                e.Handled = true;
            }
            
            // Обработка нажатия клавиши Escape для выхода из полноэкранного режима
            if (e.Key == Key.Escape && WindowState == WindowState.Maximized && WindowStyle == WindowStyle.None)
            {
                ExitFullscreenMode();
                UpdateFullscreenButtonIcon();
                e.Handled = true;
            }
        }

        [DllImport("user32.dll")]
        private static extern IntPtr FindWindow(string className, string windowName);

        [DllImport("user32.dll")]
        private static extern bool ShowWindow(IntPtr hWnd, int nCmdShow);
    }
    
    public class InputDialog : System.Windows.Window
    {
        private TextBox txtAnswer;
        private Button btnDialogOk;
        
        public string Answer { get; private set; }
        
        public InputDialog(string question, string title)
        {
            this.Title = title;
            
            // Создаем элементы диалогового окна
            Grid grid = new Grid();
            grid.Margin = new Thickness(10);
            
            // Определяем строки
            grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            
            // Добавляем текст вопроса
            TextBlock questionText = new TextBlock();
            questionText.Text = question;
            questionText.Margin = new Thickness(0, 0, 0, 10);
            Grid.SetRow(questionText, 0);
            grid.Children.Add(questionText);
            
            // Добавляем поле ввода
            txtAnswer = new TextBox();
            txtAnswer.Margin = new Thickness(0, 0, 0, 10);
            Grid.SetRow(txtAnswer, 1);
            grid.Children.Add(txtAnswer);
            
            // Добавляем кнопки
            StackPanel buttonsPanel = new StackPanel();
            buttonsPanel.Orientation = Orientation.Horizontal;
            buttonsPanel.HorizontalAlignment = HorizontalAlignment.Right;
            
            Button btnDialogCancel = new Button();
            btnDialogCancel.Content = "Отмена";
            btnDialogCancel.Margin = new Thickness(5, 0, 0, 0);
            btnDialogCancel.Click += (sender, e) => { this.DialogResult = false; this.Close(); };
            
            btnDialogOk = new Button();
            btnDialogOk.Content = "OK";
            btnDialogOk.IsDefault = true;
            btnDialogOk.Click += BtnDialogOk_Click;
            
            buttonsPanel.Children.Add(btnDialogOk);
            buttonsPanel.Children.Add(btnDialogCancel);
            
            Grid.SetRow(buttonsPanel, 2);
            grid.Children.Add(buttonsPanel);
            
            // Добавляем сетку в окно
            this.Content = grid;
            
            // Настройки окна
            this.Width = 300;
            this.SizeToContent = SizeToContent.Height;
            this.WindowStartupLocation = WindowStartupLocation.CenterOwner;
            this.ResizeMode = ResizeMode.NoResize;
        }
        
        private void BtnDialogOk_Click(object sender, RoutedEventArgs e)
        {
            Answer = txtAnswer.Text;
            DialogResult = true;
            Close();
        }
    }
}
