using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;

namespace PipeDown.Services;

/// <summary>
/// Thread-safe, atomic Win32 clipboard helper designed to prevent WPF/OLE's
/// CLIPBRD_E_CANT_OPEN (0x800401D0) race when RDP (rdpclip.exe), clipboard history,
/// remote-desktop tools, or clipboard monitors briefly lock the Windows clipboard.
/// </summary>
public static class ClipboardHelper
{
    private const uint CF_UNICODETEXT = 13;
    private const uint GMEM_MOVEABLE = 0x0002;
    private const int SetMaxAttempts = 25;
    private const int SetRetryDelayMs = 25;
    private const int GetMaxAttempts = 10;
    private const int GetRetryDelayMs = 20;

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool OpenClipboard(IntPtr hWndNewOwner);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool CloseClipboard();

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool EmptyClipboard();

    [DllImport("user32.dll", SetLastError = true)]
    private static extern IntPtr SetClipboardData(uint uFormat, IntPtr hMem);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern IntPtr GetClipboardData(uint uFormat);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool IsClipboardFormatAvailable(uint format);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr GlobalAlloc(uint uFlags, UIntPtr dwBytes);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr GlobalLock(IntPtr hMem);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GlobalUnlock(IntPtr hMem);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr GlobalFree(IntPtr hMem);

    public static bool TrySetText(string? text, IntPtr ownerHwnd, out string? errorMessage)
    {
        errorMessage = null;
        string safeText = text ?? "";
        int lastWin32Error = 0;

        for (int attempt = 0; attempt < SetMaxAttempts; attempt++)
        {
            if (!OpenClipboard(ownerHwnd))
            {
                lastWin32Error = Marshal.GetLastWin32Error();
                Thread.Sleep(SetRetryDelayMs);
                continue;
            }

            try
            {
                if (!EmptyClipboard())
                {
                    lastWin32Error = Marshal.GetLastWin32Error();
                    return false;
                }

                int charCount = safeText.Length + 1;
                UIntPtr byteCount = (UIntPtr)((ulong)charCount * sizeof(char));
                IntPtr hGlobal = GlobalAlloc(GMEM_MOVEABLE, byteCount);
                if (hGlobal == IntPtr.Zero)
                {
                    lastWin32Error = Marshal.GetLastWin32Error();
                    errorMessage = $"Failed to allocate clipboard memory (Win32 error {lastWin32Error}).";
                    return false;
                }

                bool transferredToClipboard = false;
                try
                {
                    IntPtr lockedPtr = GlobalLock(hGlobal);
                    if (lockedPtr == IntPtr.Zero)
                    {
                        lastWin32Error = Marshal.GetLastWin32Error();
                        continue;
                    }

                    try
                    {
                        if (safeText.Length > 0)
                            Marshal.Copy(safeText.ToCharArray(), 0, lockedPtr, safeText.Length);
                        Marshal.WriteInt16(lockedPtr, safeText.Length * sizeof(char), 0);
                    }
                    finally
                    {
                        GlobalUnlock(hGlobal);
                    }

                    if (SetClipboardData(CF_UNICODETEXT, hGlobal) == IntPtr.Zero)
                    {
                        lastWin32Error = Marshal.GetLastWin32Error();
                        continue;
                    }

                    // Windows now owns hGlobal; never call GlobalFree on success.
                    transferredToClipboard = true;
                    return true;
                }
                finally
                {
                    if (!transferredToClipboard)
                        GlobalFree(hGlobal);
                }
            }
            finally
            {
                CloseClipboard();
            }
        }

        // Secondary fallback via WinForms retry loop if running on an STA thread
        if (Thread.CurrentThread.GetApartmentState() == ApartmentState.STA)
        {
            try
            {
                System.Windows.Forms.Clipboard.SetDataObject(safeText, copy: true, retryTimes: 10, retryDelay: 40);
                return true;
            }
            catch (Exception ex)
            {
                errorMessage = ex.Message;
                return false;
            }
        }

        string win32Detail = lastWin32Error != 0
            ? $"{new Win32Exception(lastWin32Error).Message} (Win32 {lastWin32Error})"
            : "Clipboard is busy.";
        errorMessage = $"Windows clipboard is locked by another app ({win32Detail}).";
        return false;
    }

    public static bool TryGetText(IntPtr ownerHwnd, out string? text)
    {
        text = null;

        for (int attempt = 0; attempt < GetMaxAttempts; attempt++)
        {
            if (!OpenClipboard(ownerHwnd))
            {
                Thread.Sleep(GetRetryDelayMs);
                continue;
            }

            try
            {
                if (!IsClipboardFormatAvailable(CF_UNICODETEXT))
                    return true;

                IntPtr handle = GetClipboardData(CF_UNICODETEXT);
                if (handle == IntPtr.Zero)
                    return true;

                IntPtr lockedPtr = GlobalLock(handle);
                if (lockedPtr == IntPtr.Zero)
                    return false;

                try
                {
                    text = Marshal.PtrToStringUni(lockedPtr);
                    return true;
                }
                finally
                {
                    GlobalUnlock(handle);
                }
            }
            finally
            {
                CloseClipboard();
            }
        }

        return false;
    }

    public static bool TryWriteFallbackReportFile(string report, out string filePath, out string? errorMessage)
    {
        filePath = Path.Combine(Path.GetTempPath(), "PipeDown_Diagnostic_Report.txt");
        errorMessage = null;
        try
        {
            File.WriteAllText(filePath, report ?? "", new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
            Process.Start(new ProcessStartInfo
            {
                FileName = filePath,
                UseShellExecute = true
            });
            return true;
        }
        catch (Exception ex)
        {
            errorMessage = ex.Message;
            return false;
        }
    }
}
