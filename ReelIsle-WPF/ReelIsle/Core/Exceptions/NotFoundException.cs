using System;

namespace ReelIsle.Core.Exceptions
{
    public class NotFoundException : Exception
    {
        public NotFoundException(string fileName)
            : base($"{SuperControls.Style.LangManager.GetValueByKey("NotFound")} {fileName}")
        {
        }
    }
}
