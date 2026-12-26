using SuperControls.Style;
using System;

namespace ReelIsle.Core.Exceptions
{
    public class CrawlerNotFoundException : Exception
    {
        public CrawlerNotFoundException() : base(LangManager.GetValueByKey("NoCrawler"))
        {
        }
    }
}
