using SuperControls.Style;
using System;

namespace ReelIsle.Core.Exceptions
{
    public class DirCreateFailedException : Exception
    {
        public DirCreateFailedException(string dir) : base($"{LangManager.GetValueByKey("CreateDirFailed")} {dir}")
        {
        }
    }
}
