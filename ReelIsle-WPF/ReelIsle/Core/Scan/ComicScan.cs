using ReelIsle.Core.Enums;
using System.Collections.Generic;

namespace ReelIsle.Core.Scan
{
    public class ComicScan : PictureScan
    {
        public ComicScan(List<string> scanPaths, List<string> filePaths, IEnumerable<string> fileExt = null, DataType dataType = DataType.Picture) : base(scanPaths, filePaths, fileExt, dataType)
        {
            this.dataType = DataType.Comics;
        }
    }
}
