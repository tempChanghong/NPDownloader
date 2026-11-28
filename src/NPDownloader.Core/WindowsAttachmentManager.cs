using System;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;

namespace NPDownloader.Core
{
    internal static class WindowsAttachmentManager
    {
        private static readonly Guid AttachmentServices = new("4125dd96-e03a-4103-8f70-e0597d803b9c");

        internal static Task SaveAsync(string localPath, Uri source)
        {
            var completion = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var native = new Thread(() =>
            {
                try { Save(localPath, source); completion.SetResult(true); }
                catch (Exception error) { completion.SetException(error); }
            }) { IsBackground = true };
            // Attachment Services does not expose its interface through an MTA proxy on Windows 10.
            native.SetApartmentState(ApartmentState.STA);
            native.Start();
            return completion.Task;
        }

        private static void Save(string localPath, Uri source)
        {
            var type = Type.GetTypeFromCLSID(AttachmentServices, throwOnError: true);
            var attachment = (IAttachmentExecute)Activator.CreateInstance(type);
            try
            {
                attachment.SetClientTitle("NPDownloader");
                attachment.SetLocalPath(localPath);
                attachment.SetSource(source.AbsoluteUri);
                attachment.Save();
            }
            finally { Marshal.FinalReleaseComObject(attachment); }
        }

        // Slot order is the Windows SDK IAttachmentExecute contract.
        [ComImport, Guid("73db1241-1e85-4581-8e4f-a81e1d0f8c57"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IAttachmentExecute
        {
            void SetClientTitle([MarshalAs(UnmanagedType.LPWStr)] string title);
            void SetClientGuid(ref Guid client);
            void SetLocalPath([MarshalAs(UnmanagedType.LPWStr)] string path);
            void SetFileName([MarshalAs(UnmanagedType.LPWStr)] string name);
            void SetSource([MarshalAs(UnmanagedType.LPWStr)] string source);
            void SetReferrer([MarshalAs(UnmanagedType.LPWStr)] string referrer);
            void CheckPolicy();
            void Prompt(IntPtr window, int prompt, out int action);
            void Save();
        }
    }
}
