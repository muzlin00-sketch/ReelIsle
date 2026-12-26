using ReelIsle.Core.Config.Base;

namespace ReelIsle.Core.WindowConfig
{
    public class Filter : AbstractConfig
    {
        private Filter() : base($"WindowConfig.Filter")
        {
            Width = 400;
            Height = 600;
        }

        private static Filter _instance = null;

        public static Filter CreateInstance()
        {
            if (_instance == null)
                _instance = new Filter();

            return _instance;
        }

        public double X { get; set; }

        public double Y { get; set; }

        public double Width { get; set; }

        public double Height { get; set; }
    }
}
