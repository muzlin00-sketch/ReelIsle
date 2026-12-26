using SuperControls.Style;
using System;

namespace ReelIsle.Core.Exceptions
{
    public class CrawlerNotSupportException : Exception
    {
        public CrawlerNotSupportException() : base(LangManager.GetValueByKey("NotSupportCrawler"))
        {
        }
    }
}
