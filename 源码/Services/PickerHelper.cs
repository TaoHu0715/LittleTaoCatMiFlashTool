using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Windows.Graphics;
using Windows.Storage.Pickers;

namespace RomExtractor.Services;

/// <summary>WinUI 3 的 Picker 需要绑定窗口句柄。</summary>
public static class PickerHelper
{
    private static IntPtr GetHwnd(Window window)
    {
        var hwnd = WinRT.Interop.WindowNative.GetWindowHandle(window);
        return hwnd;
    }

    public static FileSavePicker NewSavePicker(Window window, string title, string suggestedName, IEnumerable<string> filters)
    {
        var picker = new FileSavePicker();
        WinRT.Interop.InitializeWithWindow.Initialize(picker, GetHwnd(window));
        picker.SuggestedStartLocation = PickerLocationId.Downloads;
        picker.SuggestedFileName = suggestedName;
        foreach (var f in filters) picker.FileTypeChoices.Add(f.TrimStart('.'), new[] { f });
        return picker;
    }

    public static FileOpenPicker NewFilePicker(Window window, string title, string fileTypeFilter)
    {
        var picker = new FileOpenPicker();
        WinRT.Interop.InitializeWithWindow.Initialize(picker, GetHwnd(window));
        picker.SuggestedStartLocation = PickerLocationId.Downloads;
        picker.ViewMode = PickerViewMode.List;
        picker.FileTypeFilter.Add(fileTypeFilter);
        return picker;
    }

    public static FileOpenPicker NewFilePicker(Window window, string title, IEnumerable<string> filters)
    {
        var picker = new FileOpenPicker();
        WinRT.Interop.InitializeWithWindow.Initialize(picker, GetHwnd(window));
        picker.SuggestedStartLocation = PickerLocationId.Downloads;
        picker.ViewMode = PickerViewMode.List;
        foreach (var f in filters) picker.FileTypeFilter.Add(f);
        return picker;
    }

    public static FolderPicker NewFolderPicker(Window window, string title)
    {
        var picker = new FolderPicker();
        WinRT.Interop.InitializeWithWindow.Initialize(picker, GetHwnd(window));
        picker.SuggestedStartLocation = PickerLocationId.Downloads;
        picker.FileTypeFilter.Add("*");
        return picker;
    }
}
