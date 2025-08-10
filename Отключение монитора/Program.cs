// Copyright (c) 2025 Otto
// Лицензия: MIT (см. LICENSE)

using System;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Text;
using System.Threading;
using System.Runtime.InteropServices;
using System.Drawing;
using System.Windows.Forms;
using System.Collections.Generic;
using System.Linq;

namespace Отключение_монитора
{
    // Режим работы мониторов вне заданного периода
    enum OutsideMode
    {
        Extend, // Расширение рабочего стола
        Clone   // Дублирование экранов
    }

    // Установленное состояние мониторов в данный момент
    enum DesiredState
    {
        OnlyMonitor1, // Работает только монитор 1
        OnlyMonitor2, // Работает только монитор 2
        Extend,       // Расширенный режим
        Clone         // Дублированный режим
    }

    class Program
    {
        private static readonly string ConfigPath = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "settings.conf");   // Путь до конфига
        private static readonly string LogPath = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "log_Monitor.txt");    // Путь к лог-файлу
        private static readonly object LogLock = new();         // Блокировка логов
        private static readonly object SettingsLock = new();    // Блокировка настроек

        private static string DisplaySwitchPath = "";           // Полный путь к утилите "DisplaySwitch"
        private static volatile bool _keepRunning = true;       // Флаг работы фонового цикла

        // Текущее состояние настроек (обновляется из консоли)
        private static Settings _settings;

        // --- Трей и UI ---
        private static NotifyIcon _trayIcon;
        private static ContextMenuStrip _trayMenu;
        private static ToolStripMenuItem _miOpenConsole;
        private static Thread _workerThread;
        private static volatile bool _consoleOpen = false; // Открыта ли сейчас "консоль настроек"

        // Иконки для пунктов меню (кэш)
        private static Image _iconConsole, _iconLog, _iconConfig, _iconFolder, _iconExit;

        // Одиночный экземпляр приложения (мьютекс)
        private static Mutex _singleInstanceMutex; // Хранит мьютекс на время жизни процесса

        // WinAPI: управление консолью
        [DllImport("kernel32.dll", SetLastError = true)] private static extern bool AllocConsole();
        [DllImport("kernel32.dll", SetLastError = true)] private static extern bool FreeConsole();
        [DllImport("kernel32.dll")] private static extern IntPtr GetConsoleWindow();
        [DllImport("kernel32.dll")] private static extern bool SetConsoleCP(uint wCodePageID);
        [DllImport("kernel32.dll")] private static extern bool SetConsoleOutputCP(uint wCodePageID);

        // WinAPI: низкоуровневый ввод/вывод Unicode
        [DllImport("kernel32.dll", SetLastError = true)] private static extern IntPtr GetStdHandle(int nStdHandle);
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern bool ReadConsoleW(IntPtr hConsoleInput, [Out] char[] lpBuffer, uint nNumberOfCharsToRead, out uint lpNumberOfCharsRead, IntPtr pInputControl);
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern bool WriteConsoleW(IntPtr hConsoleOutput, string lpBuffer, uint nNumberOfCharsToWrite, out uint lpNumberOfCharsWritten, IntPtr lpReserved);
        [DllImport("kernel32.dll", SetLastError = true)] private static extern bool GetConsoleMode(IntPtr hConsoleHandle, out uint lpMode);
        [DllImport("kernel32.dll", SetLastError = true)] private static extern bool SetConsoleMode(IntPtr hConsoleHandle, uint dwMode);

        private const int STD_INPUT_HANDLE = -10;
        private const int STD_OUTPUT_HANDLE = -11;
        private const int STD_ERROR_HANDLE = -12;

        private const uint ENABLE_PROCESSED_INPUT = 0x0001;
        private const uint ENABLE_LINE_INPUT = 0x0002;
        private const uint ENABLE_ECHO_INPUT = 0x0004;

        private static IntPtr _hStdin = IntPtr.Zero;
        private static IntPtr _hStdout = IntPtr.Zero;
        private static IntPtr _hStderr = IntPtr.Zero;

        [STAThread]
        static void Main()
        {
            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);

            // Одиночный экземпляр: если уже запущено — покажем сообщение и выйдем
            _singleInstanceMutex = new Mutex(true, @"Local\ОтключениеМонитора_SingleInstance", out bool isNew);
            if (!isNew)
            {
                MessageBox.Show("Программа уже запущена в трее", "Отключение монитора", MessageBoxButtons.OK, MessageBoxIcon.Information);
                return;
            }

            // Инициализация лог-файла (при первом запуске — авторство)
            try
            {
                if (!File.Exists(LogPath))
                {
                    LogAuthorInfo();
                }
            }
            catch { /* Игнорируем */ }

            try
            {
                // Поиск системной утилиты "DisplaySwitch.exe"
                DisplaySwitchPath = ResolveDisplaySwitchPath();
                if (string.IsNullOrEmpty(DisplaySwitchPath))
                {
                    AppendToLog("DisplaySwitch.exe не найден. Проверьте наличие в %WINDIR%\\System32.");
                    MessageBox.Show("DisplaySwitch.exe не найден.\nПроверьте наличие в %WINDIR%\\System32.", "Отключение монитора", MessageBoxButtons.OK, MessageBoxIcon.Error);
                    return; // Завершим приложение
                }

                // Прочитаем настройки (могут отсутствовать на первом запуске)
                _settings = LoadSettings();
                if (_settings == null)
                {
                    AppendToLog("Конфиг не найден или повреждён. Настройте через «Консоль настроек…» в меню трея.");
                }

                // Запустим фоновую работу
                _workerThread = new Thread(WorkerLoop) { IsBackground = true };
                _workerThread.Start();

                // Создаём иконку трея и меню
                CreateTray();

                // Подсказка при первом старте или при отсутствии конфига
                try
                {
                    _trayIcon.BalloonTipTitle = "Отключение монитора";
                    _trayIcon.BalloonTipText = _settings == null
                    ? "Нужна настройка. Откройте «Консоль настроек…» из меню трея."
                    : "Приложение работает в области уведомлений.";
                    _trayIcon.ShowBalloonTip(3500);
                }
                catch { /* Не критично */ }

                // Запуск message loop
                Application.Run();

                // Завершение: остановим фон и подчистим трей
                _keepRunning = false;
                try { _workerThread?.Join(2000); } catch { }
                try
                {
                    if (_trayIcon != null)
                    {
                        _trayIcon.Visible = false;
                        _trayIcon.Dispose();
                    }
                }
                catch { }
            }
            catch (Exception ex)
            {
                AppendToLog("Критическая ошибка: " + ex.Message);
                MessageBox.Show("Критическая ошибка:\n" + ex.Message, "Отключение монитора", MessageBoxButtons.OK, MessageBoxIcon.Error);
            }
        }

        // Фоновый рабочий цикл: применяет нужное состояние дисплеев по расписанию
        private static void WorkerLoop()
        {
            DesiredState? current = null; // Текущее применённое состояние

            while (_keepRunning)
            {
                try
                {
                    Settings s = null;
                    lock (SettingsLock) s = _settings;

                    if (s == null)
                    {
                        // Нет настроек — ждём, пока пользователь настроит через консоль
                        Thread.Sleep(1000);
                        continue;
                    }

                    var desired = GetDesiredStateForNow(s); // Вычисляем целевое состояние

                    // Применяем только при изменении
                    if (!current.HasValue || desired != current.Value)
                    {
                        ApplyState(desired, current.HasValue ? "смена периода" : "старт работы");
                        current = desired;
                    }

                    Thread.Sleep(1000); // Тик раз в секунду
                }
                catch (Exception ex)
                {
                    AppendToLog($"[Worker] Ошибка: {ex.Message}");
                    Thread.Sleep(3000);
                }
            }

            AppendToLog("Завершение работы...");
        }

        // Создание иконки трея и меню
        private static void CreateTray()
        {
            _trayIcon = new NotifyIcon
            {
                Icon = LoadTrayIcon(),
                Visible = true,
                Text = "Отключение монитора"
            };

            _trayMenu = new ContextMenuStrip
            {
                ShowImageMargin = true // Показывать столбец с иконками
            };

            // Подгружаем PNG-иконки из Embedded Resource
            _iconConsole = LoadMenuIcon("ConsoleIcon.png");
            _iconLog = LoadMenuIcon("LogIcon.png");
            _iconConfig = LoadMenuIcon("ConfigIcon.png");
            _iconFolder = LoadMenuIcon("FolderIcon.png");
            _iconExit = LoadMenuIcon("exitIcon.png");

            // Пункты меню с иконками
            _miOpenConsole = new ToolStripMenuItem("Консоль настроек...", _iconConsole, (s, e) => OpenSettingsConsoleAsync());
            _trayMenu.Items.Add(_miOpenConsole);

            _trayMenu.Items.Add(new ToolStripSeparator());
            _trayMenu.Items.Add(new ToolStripMenuItem("Открыть лог", _iconLog, (s, e) => OpenWithNotepad(LogPath)));
            _trayMenu.Items.Add(new ToolStripMenuItem("Открыть конфиг", _iconConfig, (s, e) => OpenWithNotepad(ConfigPath)));
            _trayMenu.Items.Add(new ToolStripMenuItem("Папка программы", _iconFolder, (s, e) => OpenFolder(AppDomain.CurrentDomain.BaseDirectory)));

            _trayMenu.Items.Add(new ToolStripSeparator());
            _trayMenu.Items.Add(new ToolStripMenuItem("Выход", _iconExit, (s, e) => ExitApp()));

            _trayIcon.ContextMenuStrip = _trayMenu;
            _trayIcon.DoubleClick += (s, e) => OpenSettingsConsoleAsync();

            // На выходе приложения — подчистим ресурсы и мьютекс
            Application.ApplicationExit += (s, e) =>
            {
                try
                {
                    if (_trayIcon != null)
                    {
                        _trayIcon.Visible = false;
                        _trayIcon.Dispose();
                    }
                }
                catch { }
                try { _singleInstanceMutex?.ReleaseMutex(); _singleInstanceMutex?.Dispose(); } catch { }
            };
        }

        // Асинхронный запуск консоли настроек (не блокируем UI-поток)
        private static void OpenSettingsConsoleAsync()
        {
            if (_consoleOpen) return;   // Уже открыта
            _consoleOpen = true;
            if (_miOpenConsole != null) _miOpenConsole.Enabled = false;

            var t = new Thread(() =>
            {
                try
                {
                    RunSettingsConsole();   // Запускаем консоль в отдельном STA-потоке
                }
                finally
                {
                    // Вернём доступность пункта меню в UI-потоке
                    try
                    {
                        if (_trayMenu != null && !_trayMenu.IsDisposed)
                        {
                            _trayMenu.BeginInvoke((Action)(() =>
                            {
                                if (_miOpenConsole != null) _miOpenConsole.Enabled = true;
                            }));
                        }
                    }
                    catch { }
                    _consoleOpen = false;
                }
            })
            {
                IsBackground = true
            };
            t.SetApartmentState(ApartmentState.STA);
            t.Start();
        }

        // Содержимое интерактивной "консоли настроек"
        private static void RunSettingsConsole()
        {
            try
            {
                if (!AllocConsole())
                {
                    AppendToLog("Не удалось создать консоль настроек.");
                    MessageBox.Show("Не удалось открыть консоль настроек.", "Отключение монитора", MessageBoxButtons.OK, MessageBoxIcon.Error);
                    return;
                }

                BindConsoleStreams(); // Настраиваем кодировки/потоки для кириллицы

                // Блокируем закрытие процесса по "Ctrl+C"
                Console.CancelKeyPress += (s, e) => { e.Cancel = true; };

                ShowAuthorInfoConsole();

                Settings current;
                lock (SettingsLock) current = _settings;

                if (current != null)
                {
                    Console.WriteLine("Текущие настройки:");
                    PrintSettings(current);
                    Console.Write("\nИзменить настройки? (Д/Н): ");
                    var answer = ReadLineFromConsole(); // Unicode-чтение (поддержка 'Д', 'ДА', 'Y')

                    if (IsYesAnswer(answer))
                    {
                        var updated = AskSettingsFromUser();
                        SaveSettings(updated, "обновлены");
                        lock (SettingsLock) _settings = updated;
                        Console.WriteLine("\nНастройки обновлены.");
                    }
                    else
                    {
                        Console.WriteLine("Оставляем текущие настройки без изменений.");
                    }
                }
                else
                {
                    Console.WriteLine("Конфигурация отсутствует или повреждена — требуется первичная настройка.\n");
                    var created = AskSettingsFromUser();
                    SaveSettings(created, "созданы");
                    lock (SettingsLock) _settings = created;
                    Console.WriteLine("\nНастройки сохранены.");
                }

                Console.WriteLine("\nГотово. Консоль будет закрыта.");
                Thread.Sleep(500); // Небольшая пауза, чтобы текст успел отрисоваться
            }
            catch (Exception ex)
            {
                AppendToLog("Ошибка в консоли настроек: " + ex.Message);
                try { Console.WriteLine("Ошибка: " + ex.Message); Thread.Sleep(1200); } catch { }
            }
            finally
            {
                try { UnbindConsoleStreams(); } catch { }
                try { FreeConsole(); } catch { }
            }
        }

        // Аккуратное завершение приложения
        private static void ExitApp()
        {
            // Если открыта консоль настроек — предупредим
            if (_consoleOpen)
            {
                var res = MessageBox.Show("Сначала закройте «Консоль настроек». Закрыть принудительно?",
                "Отключение монитора", MessageBoxButtons.YesNo, MessageBoxIcon.Warning);
                if (res == DialogResult.Yes)
                {
                    try { FreeConsole(); } catch { }
                }
                else
                {
                    return;
                }
            }

            _keepRunning = false;                    // Остановим воркер
            try { _workerThread?.Join(1500); } catch { }
            try
            {
                if (_trayIcon != null)
                {
                    _trayIcon.Visible = false;
                    _trayIcon.Dispose();
                }
            }
            catch { }

            // Освобождаем мьютекс одиночного экземпляра
            try { _singleInstanceMutex?.ReleaseMutex(); _singleInstanceMutex?.Dispose(); } catch { }

            Application.Exit();
        }

        // Настраивает кодировку консоли и переназначает стандартные потоки
        private static void BindConsoleStreams()
        {
            try
            {
                ConfigureConsoleEncoding(); // Настроим кодировку (866 -> 1251 -> UTF-8)

                // Получаем стандартные дескрипторы
                _hStdin = GetStdHandle(STD_INPUT_HANDLE);
                _hStdout = GetStdHandle(STD_OUTPUT_HANDLE);
                _hStderr = GetStdHandle(STD_ERROR_HANDLE);

                // ВЫВОД: перенаправляем на Unicode-писатели (WriteConsoleW)
                var stdOutStream = Console.OpenStandardOutput();
                var stdErrStream = Console.OpenStandardError();
                Console.SetOut(new UnicodeConsoleWriter(_hStdout, stdOutStream));
                Console.SetError(new UnicodeConsoleWriter(_hStderr, stdErrStream));

                // ВВОД: основной поток оставим, но чувствительный ввод читаем через ReadConsoleW
                var inStream = new StreamReader(Console.OpenStandardInput(), Console.InputEncoding);
                Console.SetIn(inStream);

                try { Console.Title = "Отключение монитора — консоль настроек"; } catch { }
            }
            catch { /* Игнорируем, если окружение не позволяет */ }
        }

        // Пытается выбрать рабочую кодировку (CP866 -> CP1251 -> UTF-8)
        private static void ConfigureConsoleEncoding()
        {
            try
            {
                // OEM 866 — лучший вариант для кириллицы
                if (SetConsoleCP(866) && SetConsoleOutputCP(866))
                {
                    var e = Encoding.GetEncoding(866);
                    Console.InputEncoding = e;
                    Console.OutputEncoding = e;
                    return;
                }

                // Windows-1251
                if (SetConsoleCP(1251) && SetConsoleOutputCP(1251))
                {
                    var e = Encoding.GetEncoding(1251);
                    Console.InputEncoding = e;
                    Console.OutputEncoding = e;
                    return;
                }

                // UTF-8 — запасной вариант
                if (SetConsoleCP(65001) && SetConsoleOutputCP(65001))
                {
                    var e = new UTF8Encoding(false);
                    Console.InputEncoding = e;
                    Console.OutputEncoding = e;
                    return;
                }

                // В худшем случае, по умолчанию — UTF-8
                Console.InputEncoding = Encoding.UTF8;
                Console.OutputEncoding = Encoding.UTF8;
            }
            catch
            {
                try
                {
                    Console.InputEncoding = Encoding.UTF8;
                    Console.OutputEncoding = Encoding.UTF8;
                }
                catch { }
            }
        }

        // Отвязывает приложение от консольных потоков
        private static void UnbindConsoleStreams()
        {
            try
            {
                Console.SetOut(TextWriter.Synchronized(TextWriter.Null));
                Console.SetError(TextWriter.Synchronized(TextWriter.Null));
                Console.SetIn(new StreamReader(Stream.Null));
                _hStdin = _hStdout = _hStderr = IntPtr.Zero;
            }
            catch { }
        }

        // Читает строку Unicode через ReadConsoleW (надёжно для кириллицы)
        private static string ReadLineFromConsole()
        {
            try
            {
                if (_hStdin == IntPtr.Zero) _hStdin = GetStdHandle(STD_INPUT_HANDLE);
                if (_hStdin == IntPtr.Zero || _hStdin == new IntPtr(-1))
                {
                    var fallback = Console.ReadLine() ?? "";
                    return fallback;
                }

                // Включим линейный/эхо режим (по возможности)
                if (GetConsoleMode(_hStdin, out uint mode))
                {
                    uint desired = mode | ENABLE_LINE_INPUT | ENABLE_ECHO_INPUT | ENABLE_PROCESSED_INPUT;
                    if (desired != mode) SetConsoleMode(_hStdin, desired);
                }

                char[] buf = new char[1024];
                if (ReadConsoleW(_hStdin, buf, (uint)buf.Length, out uint read, IntPtr.Zero))
                {
                    int len = (int)read;
                    if (len <= 0) return string.Empty;
                    string s = new(buf, 0, len);

                    // Убираем \r\n в конце
                    s = s.Replace("\r", "").Replace("\n", "");
                    return s;
                }

                // Фолбэк на стандартный ввод
                return Console.ReadLine() ?? "";
            }
            catch
            {
                return Console.ReadLine() ?? "";
            }
        }

        // Проверка ответа на подтверждение ('Y', 'Д', 'ДА')
        private static bool IsYesAnswer(string s)
        {
            var t = (s ?? "").Trim().ToUpperInvariant();
            return t == "Y" || t == "Д" || t == "ДА";
        }

        // Вывод информации об авторе (в консоль)
        static void ShowAuthorInfoConsole()
        {
            Console.WriteLine("Автор Otto (ver.09.08.25)");
            Console.WriteLine("Cсылка на проект: https://gitflic.ru/project/otto/otkluchenie-monitora");
            Console.WriteLine();
        }

        // Информация об авторе в лог (однократно при создании лога)
        static void LogAuthorInfo()
        {
            AppendToLog("Автор Otto (ver.09.08.25)");
            AppendToLog("Cсылка на проект: https://gitflic.ru/project/otto/otkluchenie-monitora\n");
        }

        // Печатает текущие настройки (в консоль)
        static void PrintSettings(Settings s)
        {
            string period = string.Format("{0} — {1}", FormatTime(s.StartTime), FormatTime(s.EndTime));
            bool crossesMidnight = s.StartTime > s.EndTime;

            Console.WriteLine("- Отключать в период: монитор {0} ({1})",
            s.DisabledMonitor,
            (s.DisabledMonitor == 1 ? "будет работать только монитор 2" : "будет работать только монитор 1"));
            Console.WriteLine("- Вне периода: {0}", (s.ModeOutsideWindow == OutsideMode.Extend ? "Расширить рабочий стол" : "Дублировать экраны"));
            Console.WriteLine("- Период: {0}{1}", period, (crossesMidnight ? " (с переходом через полночь)" : ""));
        }

        // Запрашивает у пользователя настройки (консоль)
        static Settings AskSettingsFromUser()
        {
            var s = new Settings();

            // Отключаемый монитор
            Console.WriteLine("Какой монитор нужно отключать в заданный период?");
            Console.WriteLine("1 - Монитор 1 (обычно основной/встроенный)");
            Console.WriteLine("2 - Монитор 2 (обычно внешний)");
            Console.Write("Введите цифру 1 или 2: ");
            s.DisabledMonitor = ReadMonitorIndex();

            // Режим работы вне периода
            Console.WriteLine("\nЧто делать вне периода (после включения)?");
            Console.WriteLine("1 - Расширить рабочий стол (Extend)");
            Console.WriteLine("2 - Дублировать экраны (Clone)");
            Console.Write("Введите цифру 1 или 2: ");
            s.ModeOutsideWindow = ReadOutsideMode();

            // Время начала и конца периода
            Console.Write("\nВведите время начала периода (чч:мм:сс или чч:мм): ");
            s.StartTime = ReadTime();

            Console.Write("Введите время окончания периода (чч:мм:сс или чч:мм): ");
            s.EndTime = ReadTime();

            // Предупреждение о круглосуточном режиме
            if (s.StartTime == s.EndTime)
                Console.WriteLine("Предупреждение: время начала равно времени окончания — период будет круглосуточным");

            return s;
        }

        // Читает из консоли номер монитора (1 или 2)
        static int ReadMonitorIndex()
        {
            while (true)
            {
                var input = (Console.ReadLine() ?? "").Trim();
                if (input == "1") return 1;
                if (input == "2") return 2;
                Console.Write("Некорректный ввод. Введите 1 или 2: ");
            }
        }

        // Читает режим работы вне периода (1 — Extend, 2 — Clone)
        static OutsideMode ReadOutsideMode()
        {
            while (true)
            {
                var input = (Console.ReadLine() ?? "").Trim();
                if (input == "1") return OutsideMode.Extend;
                if (input == "2") return OutsideMode.Clone;
                Console.Write("Некорректный ввод. Введите 1 или 2: ");
            }
        }

        // Читает время и парсит в TimeSpan
        static TimeSpan ReadTime()
        {
            while (true)
            {
                var input = (Console.ReadLine() ?? "").Trim();
                if (TryParseTime(input, out TimeSpan ts)) return ts;
                Console.Write("Неверный формат. Введите время как чч:мм:сс или чч:мм: ");
            }
        }

        // Пробует разобрать время из строки (несколько форматов)
        static bool TryParseTime(string s, out TimeSpan ts)
        {
            string[] formats = [@"hh\:mm\:ss", @"h\:m\:s", @"hh\:mm", @"h\:m", @"h\:mm", @"hh\:m"];
            return TimeSpan.TryParseExact(s, formats, CultureInfo.InvariantCulture, out ts);
        }

        // Форматирует TimeSpan в "hh:mm:ss"
        static string FormatTime(TimeSpan ts) { return ts.ToString(@"hh\:mm\:ss"); }

        // Проверяет, попадает ли now в [start,end) с поддержкой ночного перехода
        static bool IsTimeInRange(TimeSpan now, TimeSpan start, TimeSpan end)
        {
            if (start == end) return true;                 // Круглосуточно
            if (start < end) return (now >= start && now < end);
            else return (now >= start || now < end);       // Через полночь
        }

        // Вычисляет требуемое состояние мониторов на данный момент
        static DesiredState GetDesiredStateForNow(Settings s)
        {
            var now = DateTime.Now.TimeOfDay;
            bool inWindow = IsTimeInRange(now, s.StartTime, s.EndTime);

            if (inWindow) // В заданный период — отключаем один из мониторов
                return s.DisabledMonitor == 1 ? DesiredState.OnlyMonitor2 : DesiredState.OnlyMonitor1;
            else          // Вне периода — возвращаем extend/clone
                return s.ModeOutsideWindow == OutsideMode.Extend ? DesiredState.Extend : DesiredState.Clone;
        }

        // Запускает "DisplaySwitch.exe" с нужными аргументами
        static void ApplyState(DesiredState state, string reason)
        {
            // Подбираем аргумент командной строки для утилиты "DisplaySwitch"
            string args = state switch
            {
                DesiredState.OnlyMonitor1 => "/internal",
                DesiredState.OnlyMonitor2 => "/external",
                DesiredState.Extend => "/extend",
                DesiredState.Clone => "/clone",
                _ => "/extend",
            };
            try
            {
                var psi = new ProcessStartInfo
                {
                    FileName = DisplaySwitchPath,
                    Arguments = args,
                    UseShellExecute = false,
                    CreateNoWindow = true
                };

                using (var p = Process.Start(psi))
                {
                    p?.WaitForExit(); // Ждём окончания переключения
                }

                AppendToLog(string.Format("Установлен режим: {0} ({1}). Причина: {2}.", HumanState(state), args, reason));
            }
            catch (Exception ex)
            {
                AppendToLog("Ошибка при переключении режима: " + ex.Message);
            }
        }

        // Понятное имя состояния (для логов)
        static string HumanState(DesiredState s)
        {
            return s switch
            {
                DesiredState.OnlyMonitor1 => "Только монитор 1",
                DesiredState.OnlyMonitor2 => "Только монитор 2",
                DesiredState.Extend => "Расширенный рабочий стол",
                DesiredState.Clone => "Дублирование экранов",
                _ => s.ToString(),
            };
        }

        // Читает конфиг и возвращает настройки (или null при ошибке)
        static Settings LoadSettings()
        {
            try
            {
                if (!File.Exists(ConfigPath)) return null;
                var lines = File.ReadAllLines(ConfigPath, Encoding.UTF8);

                // Формат: key=value (игнорируем строки, начинающиеся с '#')
                var dict = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                foreach (var raw in lines)
                {
                    var line = (raw ?? "").Trim();
                    if (line.Length == 0) continue;
                    if (line.StartsWith("#")) continue;
                    int eq = line.IndexOf('=');
                    if (eq <= 0) continue;
                    var key = line.Substring(0, eq).Trim();
                    var val = line.Substring(eq + 1).Trim();
                    if (key.Length > 0) dict[key] = val;
                }
                if (dict.Count > 0)
                {
                    // Валидируем все ключи и значения
                    if (dict.TryGetValue("disabled_monitor", out var dmStr) &&
                    dict.TryGetValue("mode_outside", out var modeStr) &&
                    dict.TryGetValue("start_time", out var s1) &&
                    dict.TryGetValue("end_time", out var s2) &&
                    int.TryParse((dmStr ?? "").Trim(), out int disabled) &&
                    (disabled == 1 || disabled == 2) &&
                    TryParseOutsideModeConfig(modeStr, out var mode) &&
                    TryParseTime(s1, out var start) &&
                    TryParseTime(s2, out var end))
                    {
                        return new Settings
                        {
                            DisabledMonitor = disabled,
                            ModeOutsideWindow = mode,
                            StartTime = start,
                            EndTime = end
                        };
                    }
                }

                // Совместимость: старый формат (4 строки: disabled, mode, start, end)
                if (lines.Length >= 4)
                {
                    if (int.TryParse((lines[0] ?? "").Trim(), out int disabled) &&
                    (disabled == 1 || disabled == 2) &&
                    Enum.TryParse<OutsideMode>((lines[1] ?? "").Trim(), true, out OutsideMode mode) &&
                    TryParseTime((lines[2] ?? "").Trim(), out TimeSpan start) &&
                    TryParseTime((lines[3] ?? "").Trim(), out TimeSpan end))
                    {
                        return new Settings
                        {
                            DisabledMonitor = disabled,
                            ModeOutsideWindow = mode,
                            StartTime = start,
                            EndTime = end
                        };
                    }
                }

                return null;
            }
            catch { return null; }
        }

        // Парсит режим вне периода из строки (extend/clone/1/2/Enum)
        private static bool TryParseOutsideModeConfig(string s, out OutsideMode mode)
        {
            var t = (s ?? "").Trim();
            if (t.Equals("extend", StringComparison.OrdinalIgnoreCase) || t == "1")
            {
                mode = OutsideMode.Extend; return true;
            }
            if (t.Equals("clone", StringComparison.OrdinalIgnoreCase) || t == "2")
            {
                mode = OutsideMode.Clone; return true;
            }
            return Enum.TryParse<OutsideMode>(t, true, out mode);
        }

        // Сохраняет настройки в файл (с комментариями) и пишет лог
        static void SaveSettings(Settings s, string action)
        {
            try
            {
                var sb = new StringBuilder();
                sb.AppendLine("# Какой монитор отключать в заданный период (1 — отключать монитор №1, 2 — отключать монитор №2)");
                sb.AppendLine($"disabled_monitor={s.DisabledMonitor}");
                sb.AppendLine();
                sb.AppendLine("# Режим работы вне периода (extend — расширить рабочий стол, clone — дублировать экраны)");
                sb.AppendLine($"mode_outside={(s.ModeOutsideWindow == OutsideMode.Extend ? "extend" : "clone")}");
                sb.AppendLine();
                sb.AppendLine("# Время начала (чч:мм:сс)");
                sb.AppendLine($"start_time={s.StartTime:hh\\:mm\\:ss}");
                sb.AppendLine();
                sb.AppendLine("# Время окончания (чч:мм:сс)");
                sb.AppendLine($"end_time={s.EndTime:hh\\:mm\\:ss}");
                sb.AppendLine();
                sb.AppendLine();
                sb.AppendLine("# Справка");
                sb.AppendLine();
                sb.AppendLine("# Отключение конкретного монитора:");
                sb.AppendLine("# Поддерживается 2 монитора (основной и второстепенный), отключить можно любой из них");
                sb.AppendLine("# Поддерживается расширение мониторов и дублирование после включения");
                sb.AppendLine();
                sb.AppendLine("# Установка интервала времени поддерживается:");
                sb.AppendLine("# В прямом порядке (внутри одного календарного дня), например с 11:00:00 до 17:05:10");
                sb.AppendLine("# В инверсном виде (через полночь), например с 07:40:00 до 19:25:00");

                File.WriteAllText(ConfigPath, sb.ToString(), Encoding.UTF8);
                LogSettings(s, action);
            }
            catch (Exception ex)
            {
                AppendToLog("Ошибка сохранения настроек: " + ex.Message);
            }
        }

        // Ищет путь к "DisplaySwitch.exe" (учитывает 32/64-бит)
        static string ResolveDisplaySwitchPath()
        {
            try
            {
                var windir = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
                var system32 = Path.Combine(windir, "System32", "DisplaySwitch.exe");
                var sysnative = Path.Combine(windir, "Sysnative", "DisplaySwitch.exe");

                if (File.Exists(system32)) return system32;
                // На 64-битной ОС, если процесс 32-битный, System32 редиректится — используем Sysnative
                if (!Environment.Is64BitProcess && Environment.Is64BitOperatingSystem && File.Exists(sysnative))
                    return sysnative;

                return File.Exists(system32) ? system32 : null;
            }
            catch { return null; }
        }

        // Пишет строку в лог с таймстампом
        static void AppendToLog(string line)
        {
            try
            {
                var full = string.Format("[{0:yyyy-MM-dd HH:mm:ss}] {1}", DateTime.Now, line);
                lock (LogLock)
                {
                    File.AppendAllText(LogPath, full + Environment.NewLine, Encoding.UTF8);
                }
            }
            catch { }
        }

        // Пишет полный блок настроек в лог
        static void LogSettings(Settings s, string action)
        {
            try
            {
                var sb = new StringBuilder();
                sb.AppendLine();
                sb.AppendLine();
                sb.AppendLine(string.Format("===== [{0:yyyy-MM-dd HH:mm:ss}] Настройки {1} =====", DateTime.Now, action));
                sb.AppendLine("Отключать монитор: " + s.DisabledMonitor);
                sb.AppendLine("Вне периода: " + s.ModeOutsideWindow);
                bool crossesMidnight = s.StartTime > s.EndTime;
                sb.AppendLine(string.Format("Период: {0} — {1}{2}",
                FormatTime(s.StartTime),
                FormatTime(s.EndTime),
                (crossesMidnight ? " (с переходом через полночь)" : "")));
                sb.AppendLine();
                lock (LogLock)
                {
                    File.AppendAllText(LogPath, sb.ToString(), Encoding.UTF8);
                }
            }
            catch { }
        }

        // Загружает иконку приложения "icon.ico" из ресурсов
        private static Icon LoadTrayIcon()
        {
            try
            {
                var asm = typeof(Program).Assembly;
                using var stream = asm.GetManifestResourceStream("Отключение_монитора.icon.ico");
                if (stream != null)
                    return new Icon(stream);
            }
            catch { }

            // Если не нашли ресурс — стандартная иконка
            return SystemIcons.Application;
        }

        // Загрузка PNG-иконки из Embedded Resource (папка Resources)
        private static Image LoadMenuIcon(string fileName)
        {
            try
            {
                var asm = typeof(Program).Assembly;
                // Ищем ресурс по имени (поддерживаем как Resources.X.png, так и просто X.png)
                string resName = asm.GetManifestResourceNames()
                .FirstOrDefault(n =>
                n.EndsWith(".Resources." + fileName, StringComparison.OrdinalIgnoreCase) ||
                n.EndsWith("." + fileName, StringComparison.OrdinalIgnoreCase));
                if (resName == null) return null;
                using var s = asm.GetManifestResourceStream(resName);
                if (s == null) return null;
                return Image.FromStream(s);
            }
            catch { return null; }
        }

        // Открывает файл в Блокноте (создаёт пустой, если нет)
        private static void OpenWithNotepad(string path)
        {
            try
            {
                if (!File.Exists(path))
                    File.WriteAllText(path, "", Encoding.UTF8);

                Process.Start("notepad.exe", "\"" + path + "\"");
            }
            catch (Exception ex)
            {
                AppendToLog("Ошибка открытия файла: " + ex.Message);
            }
        }

        // Открывает папку в Проводнике
        private static void OpenFolder(string folder)
        {
            try
            {
                Process.Start(new ProcessStartInfo
                {
                    FileName = folder,
                    UseShellExecute = true
                });
            }
            catch (Exception ex)
            {
                AppendToLog("Ошибка открытия папки: " + ex.Message);
            }
        }

        // Unicode-писатель для консоли (через WriteConsoleW с фолбэком)
        class UnicodeConsoleWriter : TextWriter
        {
            private readonly IntPtr _handle;
            private readonly TextWriter _fallback;
            private static readonly Encoding Utf8NoBom = new UTF8Encoding(false);

            public UnicodeConsoleWriter(IntPtr handle, Stream fallbackStream)
            {
                _handle = handle;
                try
                {
                    _fallback = new StreamWriter(fallbackStream, Utf8NoBom) { AutoFlush = true, NewLine = Environment.NewLine };
                }
                catch
                {
                    _fallback = TextWriter.Synchronized(TextWriter.Null);
                }
            }

            public override Encoding Encoding => Utf8NoBom;

            private bool CanUseWriteConsole =>
            _handle != IntPtr.Zero && _handle != new IntPtr(-1);

            public override void Write(char value) => Write(value.ToString());

            public override void Write(string value)
            {
                if (string.IsNullOrEmpty(value)) return;

                if (CanUseWriteConsole)
                {
                    try
                    {
                        WriteConsoleW(_handle, value, (uint)value.Length, out _, IntPtr.Zero);
                        return;
                    }
                    catch { /* Фолбэк ниже */ }
                }
                _fallback.Write(value);
            }

            public override void WriteLine(string value)
            {
                Write(value);
                Write(Environment.NewLine);
            }

            public override void Flush()
            {
                try { _fallback.Flush(); } catch { }
            }
        }
    }

    // Класс "Settings" — хранит все пользовательские настройки программы
    class Settings
    {
        public int DisabledMonitor { get; set; }             // Какой монитор отключать в заданный период
        public OutsideMode ModeOutsideWindow { get; set; }   // Режим вне периода отключения
        public TimeSpan StartTime { get; set; }              // Время начала периода отключения
        public TimeSpan EndTime { get; set; }                // Время окончания периода отключения
    }
}