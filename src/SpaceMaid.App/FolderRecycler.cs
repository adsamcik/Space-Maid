using System.IO;
using System.Runtime.InteropServices;
using SpaceMaid.Core.Analysis;

#if SPACEMAID_AGENT_RECYCLER
namespace SpaceMaid.Extensions.Agents;
#else
namespace SpaceMaid.App;
#endif

internal sealed record RecycleResult(bool Cancelled, string? RecycledPath);
internal sealed class RecycleUnavailableException(string item, bool mayHaveMoved)
    : IOException($"Windows can’t move this {item} to the Recycle Bin.")
{
    public bool MayHaveMoved { get; } = mayHaveMoved;
}

// Windows owns the Recycle Bin. Run its silent COM operation on a dedicated
// STA; the cleanup run owns progress, cancellation and error presentation.
internal static class FolderRecycler
{
    internal const int CancelledHResult = unchecked((int)0x800704C7);
    internal const int CannotRecycleHResult = unchecked((int)0x80070032);
    private const int ShellUserCancelled = unchecked((int)0x80270000);
    private const int ShellEngineCancelled = unchecked((int)0x80270001);
    private const int AccessDenied = unchecked((int)0x80070005);
    private const int UnspecifiedFailure = unchecked((int)0x80004005);
    private const uint OperationFlags = 0x00080000 | 0x20000000 | 0x00100000 | 0x00000614;
    private const uint ShowElevationPrompt = 0x00040000; // FOFX_SHOWELEVATIONPROMPT
    private const uint RecycleIfPossible = 0x80; // TSF_DELETE_RECYCLE_IF_POSSIBLE

    internal sealed class PermissionException(string message, int result) : IOException(message, result);
    internal sealed class RepairablePermissionException(string path, int result)
        : IOException("Windows still denied access after the administrator retry.", result)
    {
        internal string ItemPath { get; } = path;
    }
    internal sealed class SharingException(int result) : IOException("A file is in use. Check which apps have it open, then try again.", result);

    public static Task<RecycleResult> RecycleAsync(DeletionTarget target, nint owner, CancellationToken token,
        Action<string, object>? diagnostic = null, Action? validateContents = null)
        => StartAsync(target, owner, token, diagnostic, validateContents, administratorRetry: false);

    internal static Task<RecycleResult> RetryWithAdministratorAsync(FolderDeletionTarget target, nint owner,
        CancellationToken token, Action<string, object>? diagnostic = null)
        => RetryWithAdministratorAsync(target, owner, token, diagnostic, null);

    internal static Task<RecycleResult> RetryWithAdministratorAsync(FolderDeletionTarget target, nint owner,
        CancellationToken token, Action<string, object>? diagnostic, Action? validateContents)
        => StartAsync(target, owner, token, diagnostic, validateContents, administratorRetry: true);

    private static Task<RecycleResult> StartAsync(DeletionTarget target, nint owner, CancellationToken token,
        Action<string, object>? diagnostic, Action? validateContents, bool administratorRetry)
        => CleanupMutationLease.RunAsync(() => RecycleCapturedAsync(target, owner, token, diagnostic, validateContents, administratorRetry), token);

    private static Task<RecycleResult> RecycleCapturedAsync(DeletionTarget target, nint owner, CancellationToken token,
        Action<string, object>? diagnostic, Action? validateContents, bool administratorRetry)
    {
        var completion = new TaskCompletionSource<RecycleResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            try { completion.SetResult(Recycle(target, owner, token, diagnostic, validateContents, administratorRetry)); }
            catch (Exception ex) { completion.SetException(ex); }
        }) { IsBackground = true, Name = "Space Maid recycling" };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        return completion.Task;
    }

    private static RecycleResult Recycle(DeletionTarget target, nint owner, CancellationToken token,
        Action<string, object>? diagnostic, Action? validateContents, bool administratorRetry)
    {
        token.ThrowIfCancellationRequested();
        target.ValidateCurrent();
        validateContents?.Invoke();
        if (!target.IsDirectory) return RecycleFile(target, token, diagnostic);
        IFileOperation? operation = null;
        IShellItem? item = null;
        uint cookie = 0;
        var sink = new RecycleSink(target, token, diagnostic, validateContents);
        try
        {
            var type = Type.GetTypeFromCLSID(new("3AD05575-8857-4850-9277-11B85BDB8E09"), throwOnError: true)!;
            operation = (IFileOperation)Activator.CreateInstance(type)!;
            operation.SetOwnerWindow(owner);
            // Only a user-confirmed retry allows the Shell to show UAC.
            // Both modes retain the live guard against permanent deletion.
            uint flags = OperationFlags | (administratorRetry ? ShowElevationPrompt : 0);
            operation.SetOperationFlags(flags);
            operation.Advise(sink, out cookie);
            Guid shellItemId = typeof(IShellItem).GUID;
            Marshal.ThrowExceptionForHR(SHCreateItemFromParsingName(target.Path, 0, ref shellItemId, out item));
            operation.DeleteItem(item, null);
            token.ThrowIfCancellationRequested();
            target.ValidateCurrent();
            validateContents?.Invoke();
            diagnostic?.Invoke("recycle-native-start", new { target.Path, Flags = $"0x{flags:X8}", administratorRetry });
            int result = operation.PerformOperations();
            operation.GetAnyOperationsAborted(out bool aborted);
            diagnostic?.Invoke("recycle-native-finish", new
            {
                target.Path, HResult = $"0x{result:X8}", ItemHResult = $"0x{sink.Result:X8}",
                FinishHResult = $"0x{sink.FinishResult:X8}", aborted, sink.CallbackCount, sink.RootCompleted, sink.RecycledPath,
                sink.ItemMayHaveMoved, sink.CannotRecycle, sink.TransferAllowed, sink.ValidationError
            });
            if (sink.ValidationError is { } validation) throw new IOException(validation);
            int failure = GetShellFailure(result, sink.Result, sink.FinishResult);
            // A refused permanent transfer is a Recycle Bin refusal even when
            // Windows subsequently reports that it aborted the operation.
            if (!token.IsCancellationRequested && sink.RecycledPath is null
                && (sink.CannotRecycle || IsRecycleUnavailable(failure)))
                throw new RecycleUnavailableException("folder", sink.TransferAllowed || sink.ItemMayHaveMoved);
            if (GetCancellation(failure, administratorRetry && aborted, sink.RecycledPath, token) is { } cancellation)
                return cancellation;
            if (sink.CannotRecycle)
                throw new IOException("Windows could not recycle all items. Recheck the folder before trying again.");
            if (!administratorRetry && !sink.ItemMayHaveMoved && IsPermissionFailure(failure))
            {
                throw new PermissionException("Windows denied access. Check folder permissions, then try again.", failure);
            }
            if (administratorRetry && !sink.ItemMayHaveMoved && IsItemAccessDenied(failure)
                && sink.DeniedPath is { } deniedPath && sink.DeniedPathsAgree)
                throw new RepairablePermissionException(deniedPath, failure);
            // The Shell may label its Recycle Bin transfer as a destination
            // sharing error. Recovery still inspects only files under the source.
            if (!sink.ItemMayHaveMoved && unchecked((uint)failure) is 0x80070020 or 0x80070021 or 0x80270027 or 0x80270028)
                throw new SharingException(failure);
            ThrowIfFailed(failure);
            if (aborted) throw new IOException("Windows stopped recycling before completion. Some contents may already have moved.");
            // A successful HRESULT alone is insufficient: a non-null new item
            // is Windows' evidence that it was recycled rather than destroyed.
            if (!sink.RootCompleted || sink.RecycledPath is null)
                throw new IOException("Windows did not confirm a Recycle Bin destination. Recheck the item's location.");
            target.ValidateRecycledIdentity(sink.RecycledPath);
            diagnostic?.Invoke("recycle-verified", new { target.Path, sink.RecycledPath });
            return new(false, sink.RecycledPath);
        }
        finally
        {
            if (operation is not null)
            {
                if (cookie != 0) operation.Unadvise(cookie);
                Marshal.FinalReleaseComObject(operation);
            }
            if (item is not null) Marshal.FinalReleaseComObject(item);
        }
    }

    private static RecycleResult RecycleFile(DeletionTarget target, CancellationToken token, Action<string, object>? diagnostic)
    {
        using var pathLease = target.HoldFileRecyclePath(token, out string shellPath);
        IShellItem? item = null, parent = null, bin = null, recycled = null;
        ITransferSource? transfer = null;
        try
        {
            Guid shellItemId = typeof(IShellItem).GUID;
            Guid recycleBinId = new("B7534046-3ECB-4C18-BE4E-64CD4CB7D6AC");
            Guid transferHandlerId = new("D5E346A1-F753-4932-B403-4574800E2498");
            Guid transferSourceId = typeof(ITransferSource).GUID;
            Marshal.ThrowExceptionForHR(SHCreateItemFromParsingName(shellPath, 0, ref shellItemId, out item));
            item.GetDisplayName(0x80058000, out string source); // SIGDN_FILESYSPATH
            if (!source.Equals(shellPath, StringComparison.Ordinal))
                throw new IOException("Windows requested a file outside the confirmed location.");
            Marshal.ThrowExceptionForHR(SHGetKnownFolderItem(ref recycleBinId, 0, 0, ref shellItemId, out bin));
            item.GetParent(out parent);
            parent.BindToHandler(0, ref transferHandlerId, ref transferSourceId, out transfer);
            token.ThrowIfCancellationRequested();
            target.ValidateCurrent();

            // RecycleItem reports the failure without invoking permanent
            // deletion when the Shell cannot fit a file in the bin.
            diagnostic?.Invoke("recycle-native-start", new { target.Path, Method = "RecycleItem" });
            int result = transfer.RecycleItem(item, bin, RecycleIfPossible, out recycled);
            diagnostic?.Invoke("recycle-native-finish", new { target.Path, HResult = $"0x{result:X8}" });
            if (result is CancelledHResult or ShellUserCancelled or ShellEngineCancelled) return new(true, null);
            if (recycled is null && IsRecycleUnavailable(result))
            {
                token.ThrowIfCancellationRequested();
                target.ValidateCurrent();
                throw new RecycleUnavailableException("file", mayHaveMoved: false);
            }
            ThrowIfFailed(result);
            if (recycled is null)
                throw new IOException("Windows did not confirm a Recycle Bin destination. Recheck the item's location.");
            recycled.GetDisplayName(0x80058000, out string destination);
            target.ValidateRecycledIdentity(destination);
            diagnostic?.Invoke("recycle-verified", new { target.Path, RecycledPath = destination });
            return new(false, destination);
        }
        finally
        {
            foreach (object? itemToRelease in new object?[] { recycled, transfer, bin, parent, item })
                if (itemToRelease is not null) Marshal.FinalReleaseComObject(itemToRelease);
        }
    }

    // Testable policy gate as well as a live PreDeleteItem guard. Windows must
    // request recycling; a permanent-delete callback is never accepted.
    internal static int DeletePermission(uint flags, CancellationToken token) => token.IsCancellationRequested
        ? CancelledHResult : (flags & RecycleIfPossible) == 0 ? CannotRecycleHResult : 0;

    internal static int GetShellFailure(int operationResult, int itemResult, int finishResult)
    {
        // Preserve the item's concrete error if the engine stops because of
        // it. A user cancellation, including dismissal of UAC, takes priority.
        int failure = 0;
        int bestPriority = 0;
        ReadOnlySpan<int> results = [itemResult, finishResult, operationResult];
        foreach (int result in results)
        {
            if (result is CancelledHResult or ShellUserCancelled) return CancelledHResult;
            int priority = result switch
            {
                >= 0 => 0,
                UnspecifiedFailure => 1,
                ShellEngineCancelled => 2,
                AccessDenied => 3,
                _ => 4
            };
            if (priority <= bestPriority) continue;
            bestPriority = priority;
            failure = result;
        }
        return failure;
    }

    internal static RecycleResult? GetCancellation(int failure, bool allowAbortedResult, string? recycledPath, CancellationToken token)
        => token.IsCancellationRequested || failure is CancelledHResult or ShellEngineCancelled || allowAbortedResult && failure == 0
            ? new(true, recycledPath) : null;

    internal static bool IsPermissionFailure(int result) => unchecked((uint)result) is
        0x80070005 or 0x800702E4 or 0x80270002 or 0x80270021;

    private static bool IsItemAccessDenied(int result) => unchecked((uint)result) == 0x80270021;

    private static bool IsRecycleUnavailable(int result) => unchecked((uint)result) is
        0x80270036 or 0x80270037 or 0x80270038 or 0x8027003A;

    private static void ThrowIfFailed(int result)
    {
        if (result >= 0) return;
        // The Shell's copy-engine HRESULTs do not consistently have localized
        // exception messages. Keep the original code in the exception/log.
        string? message = unchecked((uint)result) switch
        {
            0x80070020 or 0x80070021 or 0x80270027 or 0x80270028 => "A file is in use. Close the app using it, then try again.",
            0x80270022 => "Windows denied access to the Recycle Bin. Check this drive's Recycle Bin settings.",
            0x8027003F => "Windows reported a read-only item. Check its attributes and try again.",
            _ when IsPermissionFailure(result) => "Windows denied access. Check permissions, then try again.",
            0x80270037 => "This item is too large for the Recycle Bin. Increase this drive's Recycle Bin limit, then try again.",
            0x80270036 or 0x8027003A => "The Recycle Bin is unavailable for this item. Check this drive's Recycle Bin settings.",
            0x80270038 or 0x8027001D or 0x8027001E => "This path is too long for Windows recycling. Open it in File Explorer to review it.",
            0x80070070 or 0x80270032 or 0x80270033 => "Windows has insufficient space to complete recycling.",
            _ => null
        };
        if (message is not null) throw new IOException(message, result);
        Marshal.ThrowExceptionForHR(result);
    }

    [ComVisible(true), ClassInterface(ClassInterfaceType.None)]
    private sealed class RecycleSink(DeletionTarget target, CancellationToken token,
        Action<string, object>? diagnostic, Action? validateContents) : IFileOperationProgressSink
    {
        public bool CannotRecycle { get; private set; }
        public bool TransferAllowed { get; private set; }
        public string? ValidationError { get; private set; }
        public string? RecycledPath { get; private set; }
        public int Result { get; private set; }
        public int FinishResult { get; private set; }
        public bool ItemMayHaveMoved { get; private set; }
        public string? DeniedPath { get; private set; }
        public bool DeniedPathsAgree { get; private set; } = true;
        public bool RootCompleted { get; private set; }
        public int CallbackCount { get; private set; }

        public int StartOperations() => token.IsCancellationRequested ? CancelledHResult : 0;
        public int FinishOperations(int result) { FinishResult = result; return 0; }
        public int PreDeleteItem(uint flags, IShellItem item)
        {
            CallbackCount++;
            int result = DeletePermission(flags, token);
            CannotRecycle |= result == CannotRecycleHResult;
            if (result != 0)
                diagnostic?.Invoke("recycle-delete-blocked", new { target.Path, Flags = $"0x{flags:X8}", HResult = $"0x{result:X8}" });
            if (result != 0) return result;
            try
            {
                item.GetDisplayName(0x80058000, out string path);
                if (path.Equals(target.Path, StringComparison.OrdinalIgnoreCase)) { target.ValidateCurrent(); validateContents?.Invoke(); }
                else if (!path.StartsWith(target.Path + "\\", StringComparison.OrdinalIgnoreCase))
                    throw new IOException("Windows requested an item outside the confirmed location.");
                // A recursive callback belongs to the operation already
                // authorized for the root. Do not require the old root to
                // still exist after Windows has moved it to the Recycle Bin.
                TransferAllowed = true;
                return 0;
            }
            catch (Exception ex) { ValidationError = ex.Message; return unchecked((int)0x80004005); }
        }
        public int PostDeleteItem(uint flags, IShellItem item, int result, IShellItem? newItem)
        {
            if (result < 0 && Result >= 0) Result = result;
            ItemMayHaveMoved |= result >= 0 || newItem is not null;
            try
            {
                item.GetDisplayName(0x80058000, out string source);
                bool root = source.Equals(target.Path, StringComparison.OrdinalIgnoreCase);
                if (IsItemAccessDenied(result))
                {
                    DeniedPathsAgree &= DeniedPath is null || string.Equals(DeniedPath, source, StringComparison.Ordinal);
                    DeniedPath ??= source;
                }
                if (root || result < 0)
                    diagnostic?.Invoke("recycle-delete-result", new { Path = source, Root = root, Flags = $"0x{flags:X8}", HResult = $"0x{result:X8}" });
                if (root)
                {
                    RootCompleted = result >= 0;
                    if (result >= 0 && newItem is not null)
                    {
                        newItem.GetDisplayName(0x80058000, out string path); // SIGDN_FILESYSPATH
                        RecycledPath = path;
                    }
                }
            }
            catch (COMException ex) { if (Result >= 0) Result = ex.HResult; }
            return token.IsCancellationRequested ? CancelledHResult : 0;
        }
        public int UpdateProgress(uint total, uint completed) => token.IsCancellationRequested ? CancelledHResult : 0;
        public int PreRenameItem(uint f, IShellItem i, string n) => 0;
        public int PostRenameItem(uint f, IShellItem i, string n, int r, IShellItem? j) => 0;
        public int PreMoveItem(uint f, IShellItem i, IShellItem d, string n) => 0;
        public int PostMoveItem(uint f, IShellItem i, IShellItem d, string n, int r, IShellItem? j) => 0;
        public int PreCopyItem(uint f, IShellItem i, IShellItem d, string n) => 0;
        public int PostCopyItem(uint f, IShellItem i, IShellItem d, string n, int r, IShellItem? j) => 0;
        public int PreNewItem(uint f, IShellItem d, string n) => 0;
        public int PostNewItem(uint f, IShellItem d, string n, string t, uint a, int r, IShellItem? j) => 0;
        public int ResetTimer() => 0;
        public int PauseTimer() => 0;
        public int ResumeTimer() => 0;
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode, PreserveSig = true)]
    private static extern int SHCreateItemFromParsingName(string path, nint context, ref Guid id, out IShellItem item);

    [DllImport("shell32.dll", ExactSpelling = true)]
    private static extern int SHGetKnownFolderItem(ref Guid folder, uint flags, nint token, ref Guid id, out IShellItem item);

    [ComImport, Guid("00ADB003-BDE9-45C6-8E29-D09F9353E108"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface ITransferSource
    {
        void Advise(nint sink, out uint cookie);
        void Unadvise(uint cookie);
        void SetProperties(nint properties);
        void OpenItem(IShellItem item, uint flags, ref Guid id, out nint resource);
        void MoveItem(IShellItem item, IShellItem destination, [MarshalAs(UnmanagedType.LPWStr)] string name, uint flags, out IShellItem result);
        [PreserveSig] int RecycleItem(IShellItem item, IShellItem recycleBin, uint flags, out IShellItem? result);
    }

    // Full vtables are required even though this feature only calls delete.
    [ComImport, Guid("947AAB5F-0A5C-4C13-B4D6-4BF7836FC9F8"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IFileOperation
    {
        void Advise(IFileOperationProgressSink sink, out uint cookie);
        void Unadvise(uint cookie);
        void SetOperationFlags(uint flags);
        void SetProgressMessage([MarshalAs(UnmanagedType.LPWStr)] string message);
        void SetProgressDialog(nint dialog);
        void SetProperties(nint properties);
        void SetOwnerWindow(nint owner);
        void ApplyPropertiesToItem(IShellItem item);
        void ApplyPropertiesToItems(nint items);
        void RenameItem(IShellItem item, [MarshalAs(UnmanagedType.LPWStr)] string name, IFileOperationProgressSink? sink);
        void RenameItems(nint items, [MarshalAs(UnmanagedType.LPWStr)] string name);
        void MoveItem(IShellItem item, IShellItem destination, [MarshalAs(UnmanagedType.LPWStr)] string name, IFileOperationProgressSink? sink);
        void MoveItems(nint items, IShellItem destination);
        void CopyItem(IShellItem item, IShellItem destination, [MarshalAs(UnmanagedType.LPWStr)] string name, IFileOperationProgressSink? sink);
        void CopyItems(nint items, IShellItem destination);
        void DeleteItem(IShellItem item, IFileOperationProgressSink? sink);
        void DeleteItems(nint items);
        void NewItem(IShellItem destination, uint attributes, [MarshalAs(UnmanagedType.LPWStr)] string name, [MarshalAs(UnmanagedType.LPWStr)] string template, IFileOperationProgressSink? sink);
        [PreserveSig] int PerformOperations();
        void GetAnyOperationsAborted([MarshalAs(UnmanagedType.Bool)] out bool aborted);
    }

    [ComImport, Guid("43826D1E-E718-42EE-BC55-A1E261C37BFE"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IShellItem
    {
        void BindToHandler(nint context, ref Guid handler, ref Guid id, out ITransferSource result);
        void GetParent(out IShellItem parent);
        void GetDisplayName(uint type, [MarshalAs(UnmanagedType.LPWStr)] out string name);
        void GetAttributes(uint mask, out uint attributes);
        void Compare(IShellItem other, uint hint, out int order);
    }

    [ComVisible(true), Guid("04b0f1a7-9490-44bc-96e1-4296a31252e2"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IFileOperationProgressSink
    {
        [PreserveSig] int StartOperations();
        [PreserveSig] int FinishOperations(int result);
        [PreserveSig] int PreRenameItem(uint flags, IShellItem item, [MarshalAs(UnmanagedType.LPWStr)] string name);
        [PreserveSig] int PostRenameItem(uint flags, IShellItem item, [MarshalAs(UnmanagedType.LPWStr)] string name, int result, IShellItem? newItem);
        [PreserveSig] int PreMoveItem(uint flags, IShellItem item, IShellItem destination, [MarshalAs(UnmanagedType.LPWStr)] string name);
        [PreserveSig] int PostMoveItem(uint flags, IShellItem item, IShellItem destination, [MarshalAs(UnmanagedType.LPWStr)] string name, int result, IShellItem? newItem);
        [PreserveSig] int PreCopyItem(uint flags, IShellItem item, IShellItem destination, [MarshalAs(UnmanagedType.LPWStr)] string name);
        [PreserveSig] int PostCopyItem(uint flags, IShellItem item, IShellItem destination, [MarshalAs(UnmanagedType.LPWStr)] string name, int result, IShellItem? newItem);
        [PreserveSig] int PreDeleteItem(uint flags, IShellItem item);
        [PreserveSig] int PostDeleteItem(uint flags, IShellItem item, int result, IShellItem? newItem);
        [PreserveSig] int PreNewItem(uint flags, IShellItem destination, [MarshalAs(UnmanagedType.LPWStr)] string name);
        [PreserveSig] int PostNewItem(uint flags, IShellItem destination, [MarshalAs(UnmanagedType.LPWStr)] string name, [MarshalAs(UnmanagedType.LPWStr)] string template, uint attributes, int result, IShellItem? newItem);
        [PreserveSig] int UpdateProgress(uint total, uint completed);
        [PreserveSig] int ResetTimer();
        [PreserveSig] int PauseTimer();
        [PreserveSig] int ResumeTimer();
    }
}
