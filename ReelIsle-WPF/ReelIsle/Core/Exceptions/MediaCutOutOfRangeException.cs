using SuperControls.Style;
using System;

namespace ReelIsle.Core.Exceptions
{
    public class MediaCutOutOfRangeException : Exception
    {
        public MediaCutOutOfRangeException() : base(LangManager.GetValueByKey("MediaCutOutOfRangeException"))
        {
        }
    }
}
