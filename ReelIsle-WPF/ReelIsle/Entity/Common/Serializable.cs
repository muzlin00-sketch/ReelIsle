using ReelIsle.Common;

namespace ReelIsle.Entity
{
    public class Serializable
    {
        public override string ToString()
        {
            return ClassUtils.ToString(this);
        }
    }
}
