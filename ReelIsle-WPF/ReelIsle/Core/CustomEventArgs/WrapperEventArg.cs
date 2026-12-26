using ReelIsle.Core.ORM.Wrapper;
using System;

namespace ReelIsle.Core.CustomEventArgs
{
    public class WrapperEventArg<T> : EventArgs
    {

        public WrapperEventArg() { }


        public WrapperEventArg(IWrapper<T> wrapper)
        {
            Wrapper = wrapper;
        }
        public IWrapper<T> Wrapper { get; set; }

        public string SQL { get; set; }
    }
}
