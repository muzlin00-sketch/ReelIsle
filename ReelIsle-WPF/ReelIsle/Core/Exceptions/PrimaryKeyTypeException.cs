using SuperControls.Style;
using System;

namespace ReelIsle.Core.Exceptions
{
    public class PrimaryKeyTypeException : Exception
    {
        public PrimaryKeyTypeException() : base(LangManager.GetValueByKey("PrimaryKeyNotSet"))
        {
        }
    }
}
