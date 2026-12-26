using ReelIsle.Core.Sql;
using System;
using System.Data.SQLite;

namespace ReelIsle.Entity
{
    [Obsolete]
    public class MySqlite : Sqlite
    {
        public MySqlite(string path) : base(path)
        {
            SqlitePath = path;
            cn = new SQLiteConnection("data source=" + SqlitePath);
            cn.Open();
            cmd = new SQLiteCommand();
            cmd.Connection = cn;
        }

        public void CloseDB()
        {
            this.Close();
        }
    }
}
