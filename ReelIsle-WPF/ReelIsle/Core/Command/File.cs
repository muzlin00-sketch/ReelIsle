
using ReelIsle.Common;
using ReelIsle.Core.WPF;
using System;

namespace ReelIsle.Core.Command
{
    public static class File
    {
        public static RelayCommand<string> OpenBaseDir { get; set; }

        public static RelayCommand<string> OpenDir { get; set; }

        public static RelayCommand<string> OpenSelectFile { get; set; }

        static File()
        {
            OpenBaseDir = new RelayCommand<string>(dir => ReelIsle.Common.FileHelper.TryOpenPath(AppDomain.CurrentDomain.BaseDirectory));
            OpenDir = new RelayCommand<string>(dir => ReelIsle.Common.FileHelper.TryOpenPath(dir));
            OpenSelectFile = new RelayCommand<string>(path => ReelIsle.Common.FileHelper.TryOpenSelectPath(path));
        }
    }
}
