using System;
using System.ComponentModel;
using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Automation.Peers;
using System.Windows.Automation.Provider;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Threading;
using NPDownloader.App;

internal static partial class Program
{
    private const string DesktopPrefix = "NPDownloader-Checks-";

    // The test child starts on an unselected Win32 desktop. It never switches the working desktop.
    private static int CheckWindowCommands()
    {
        string name = DesktopPrefix + Guid.NewGuid().ToString("N");
        IntPtr desktop = CreateDesktop(name, null, IntPtr.Zero, 0, 0x0087, IntPtr.Zero);
        if (desktop == IntPtr.Zero) throw NativeError("CreateDesktop");
        string report = Path.GetTempFileName();
        try
        {
            string executable = Assembly.GetExecutingAssembly().Location;
            var start = new StartupInfo
            {
                Size = Marshal.SizeOf(typeof(StartupInfo)),
                Desktop = ObjectName(GetProcessWindowStation()) + "\\" + name
            };
            var command = new StringBuilder($"\"{executable}\" --probe-window-commands \"{report}\"");
            if (!CreateProcess(executable, command, IntPtr.Zero, IntPtr.Zero, false, 0x08000000,
                    IntPtr.Zero, null, ref start, out var process))
                throw NativeError("CreateProcess on the isolated Windows desktop");
            try
            {
                uint waited = WaitForSingleObject(process.Process, 15000);
                if (waited != 0)
                {
                    TerminateProcess(process.Process, 1);
                    throw new TimeoutException("Isolated caption check did not finish.");
                }
                Console.Write(File.ReadAllText(report));
                if (!GetExitCodeProcess(process.Process, out uint code)) throw NativeError("GetExitCodeProcess");
                return (int)code;
            }
            finally
            {
                CloseHandle(process.Thread);
                CloseHandle(process.Process);
            }
        }
        finally
        {
            File.Delete(report);
            CloseDesktop(desktop);
        }
    }

    private static int ProbeWindowCommands(string report)
    {
        using var log = new StreamWriter(report, append: false);
        Console.SetOut(log);
        Console.SetError(log);
        try
        {
            if (!ObjectName(GetThreadDesktop(GetCurrentThreadId())).StartsWith(DesktopPrefix, StringComparison.Ordinal))
                throw new InvalidOperationException("The test window may only appear on its isolated desktop.");
            _ = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
            string roleFile = report + ".software-use";
            var window = new MainWindow(roleFile) { Width = 714, Height = 519 };
            bool closed = false;
            window.Closed += (_, _) => closed = true;
            window.Show();
            var view = Part<SoftwareCenterView>(window, "SoftwareCenter");
            var operation = view.GetType().GetField("_operation", Private);
            var idle = Enum.Parse(operation.FieldType, "None");
            try
            {
                var maximize = Part<Button>(window, "MaximizeRestoreButton");
                var handle = new WindowInteropHelper(window).Handle;
                Check(handle != IntPtr.Zero, "native HWND created on isolated desktop");
                CheckUseInput(window, view, roleFile, HwndSource.FromHwnd(handle));
                Click(maximize);
                Drain();
                Check(window.WindowState == WindowState.Maximized && AutomationProperties.GetName(maximize) == "还原",
                    "native maximize and accessible restore label");
                Click(maximize);
                Drain();
                Check(window.WindowState == WindowState.Normal && Math.Abs(window.ActualWidth - 714) < 3 &&
                    Math.Abs(window.ActualHeight - 519) < 3, "native restore preserves user size");
                Click(Part<Button>(window, "MinimizeWindowButton"));
                Drain();
                Check(window.WindowState == WindowState.Minimized, "native minimize");
                SystemCommands.RestoreWindow(window);
                Drain();
                operation.SetValue(view, Enum.Parse(operation.FieldType, "Installing"));
                var close = Part<Button>(window, "CloseWindowButton");
                Click(close);
                Drain();
                Check(!closed, "caption Close preserves the write-in-progress guard");
                operation.SetValue(view, idle);
                Click(close);
                Drain();
                Check(closed, "native close after operation");
            }
            finally
            {
                operation.SetValue(view, idle);
                if (!closed) window.Close();
                File.Delete(roleFile);
            }
            return 0;
        }
        catch (Exception error)
        {
            Console.Error.WriteLine(error.GetBaseException().Message);
            return 1;
        }
    }

    private static void CheckUseInput(MainWindow window, SoftwareCenterView view, string path, HwndSource source)
    {
        var classroom = Part<RadioButton>(view, "ToolsRoleButton");
        var administrator = Part<RadioButton>(view, "AdminRoleButton");
        var confirm = Part<Button>(view, "ConfirmUseButton");
        var chooser = Part<FrameworkElement>(view, "RoleChooser");
        var change = Part<Button>(window, "SoftwareRoleButton");
        var cancel = Part<Button>(view, "CancelUseButton");

        SelectFromTouchTarget(classroom);
        Check(classroom.IsChecked == true && !File.Exists(path) && chooser.IsVisible, "card tap target selects without saving");
        PressKey(classroom, Key.Right);
        Check(administrator.IsChecked == true && classroom.IsChecked == false && !File.Exists(path),
            "keyboard arrow selects exactly one role without saving");
        PressKey(administrator, Key.Enter);
        Check(administrator.IsChecked == true && chooser.IsVisible && !File.Exists(path), "Enter on a card cannot confirm");
        Check(confirm.IsVisible && confirm.IsEnabled && !confirm.IsDefault, "confirmation is available as a distinct keyboard stop");
        PressKey(confirm, Key.Enter);
        Check(SoftwareUsePreference.Read(path) == SoftwareUse.Administrator && !chooser.IsVisible,
            "keyboard Enter confirms on the footer button");

        Click(change);
        Drain();
        Check(administrator.IsChecked == true && cancel.IsVisible, "existing use is selected when entering change mode");
        SelectFromTouchTarget(classroom);
        PressKey(classroom, Key.Escape);
        Check(!chooser.IsVisible && SoftwareUsePreference.Read(path) == SoftwareUse.Administrator,
            "Escape cancels a change and preserves the confirmed use");
        Click(change);
        PressKey(administrator, Key.Left);
        Click(cancel);
        Check(!chooser.IsVisible && SoftwareUsePreference.Read(path) == SoftwareUse.Administrator,
            "footer Cancel preserves the confirmed use after a keyboard choice");

        void SelectFromTouchTarget(RadioButton card)
        {
            // Use a non-text point on the complete card, then exercise WPF's native single-selection provider.
            var found = card.InputHitTest(new Point(card.ActualWidth - 18, card.ActualHeight - 18)) as DependencyObject;
            Check(found is not null && (ReferenceEquals(found, card) || card.IsAncestorOf(found)) &&
                card.ActualHeight >= 44, "the whole role card is a usable touch target");
            var peer = FrameworkElementAutomationPeer.CreatePeerForElement(card);
            ((ISelectionItemProvider)peer.GetPattern(PatternInterface.SelectionItem)).Select();
            Drain();
        }

        void PressKey(UIElement target, Key key)
        {
            var input = new KeyEventArgs(Keyboard.PrimaryDevice, source, 1, key) { RoutedEvent = Keyboard.PreviewKeyDownEvent };
            target.RaiseEvent(input);
            if (!input.Handled)
            {
                input.RoutedEvent = Keyboard.KeyDownEvent;
                target.RaiseEvent(input);
            }
            Drain();
        }
    }

    private static string ObjectName(IntPtr handle)
    {
        var name = new StringBuilder(260);
        if (!GetUserObjectInformation(handle, 2, name, name.Capacity * sizeof(char), out _))
            throw NativeError("GetUserObjectInformation");
        return name.ToString();
    }

    private static Win32Exception NativeError(string operation)
    {
        int error = Marshal.GetLastWin32Error();
        return new Win32Exception(error, $"{operation} failed (Win32 {error}).");
    }

    private static void Drain() => Dispatcher.CurrentDispatcher.Invoke(() => { }, DispatcherPriority.ApplicationIdle);

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct StartupInfo
    {
        public int Size;
        public string Reserved, Desktop, Title;
        public int X, Y, Width, Height, XChars, YChars, Fill, Flags;
        public short Show, ReservedBytes;
        public IntPtr ReservedPointer, Input, Output, Error;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ProcessInformation
    {
        public IntPtr Process, Thread;
        public int ProcessId, ThreadId;
    }

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr CreateDesktop(string desktop, string device, IntPtr mode, uint flags, uint access, IntPtr attributes);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool GetUserObjectInformation(IntPtr handle, int index, StringBuilder value, int bytes, out int required);

    [DllImport("user32.dll")] private static extern IntPtr GetProcessWindowStation();
    [DllImport("user32.dll")] private static extern IntPtr GetThreadDesktop(uint id);
    [DllImport("user32.dll")] private static extern bool CloseDesktop(IntPtr desktop);
    [DllImport("kernel32.dll")] private static extern uint GetCurrentThreadId();
    [DllImport("kernel32.dll")] private static extern bool CloseHandle(IntPtr handle);
    [DllImport("kernel32.dll")] private static extern uint WaitForSingleObject(IntPtr handle, uint milliseconds);
    [DllImport("kernel32.dll")] private static extern bool TerminateProcess(IntPtr process, uint exitCode);
    [DllImport("kernel32.dll", SetLastError = true)] private static extern bool GetExitCodeProcess(IntPtr process, out uint exitCode);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool CreateProcess(string application, StringBuilder command, IntPtr processAttributes,
        IntPtr threadAttributes, bool inheritHandles, uint flags, IntPtr environment, string directory,
        ref StartupInfo startup, out ProcessInformation process);
}
