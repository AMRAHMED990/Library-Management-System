using System;
using System.Configuration;
using System.Data;
using System.Data.SqlClient;
using System.Threading;
using System.Threading.Tasks;

namespace Library_Manegement_System
{
    public static class Db
    {
        private static readonly string ConnectionString =
            ConfigurationManager.ConnectionStrings["LibraryDB"].ConnectionString;

        public static async Task EnsureDatabaseSchemaAsync()
        {
            try
            {
                // Ensure Role column exists in logintab
                string addRoleSql = @"
                IF NOT EXISTS (SELECT 1 FROM sys.columns WHERE object_id = OBJECT_ID('logintab') AND name = 'Role')
                BEGIN
                    ALTER TABLE logintab ADD Role NVARCHAR(20) NOT NULL CONSTRAINT DF_logintab_Role DEFAULT 'Admin';
                END";
                await ExecuteAsync(addRoleSql);

                // Ensure demo subadmin user exists
                string addSubadminSql = @"
                IF NOT EXISTS (SELECT 1 FROM logintab WHERE Username = 'subadmin')
                BEGIN
                    INSERT INTO logintab (Username, Password_Hash, Full_Name, Role)
                    VALUES (N'subadmin', CONVERT(CHAR(64), HASHBYTES('SHA2_256', N'subadmin123'), 2), N'Library Subadmin', N'Subadmin');
                END";
                await ExecuteAsync(addSubadminSql);
            }
            catch (Exception ex)
            {
                // The database may be unreachable right now; the login screen reports that when the user signs in.
                // The problem is written to Logs\app.log so it is not lost.
                AppLog.Error("Database schema check skipped", ex);
            }
        }

        public static Task<DataTable> GetTableAsync(string sql, params SqlParameter[] parameters)
        {
            return GetTableAsync(CancellationToken.None, sql, parameters);
        }

        /// <summary>Same as above, but the query stops when the token is cancelled.</summary>
        public static async Task<DataTable> GetTableAsync(CancellationToken token, string sql, params SqlParameter[] parameters)
        {
            using (SqlConnection con = new SqlConnection(ConnectionString))
            using (SqlCommand cmd = new SqlCommand(sql, con))
            {
                cmd.Parameters.AddRange(parameters);
                await con.OpenAsync(token);

                DataTable table = new DataTable();
                using (SqlDataReader reader = await cmd.ExecuteReaderAsync(token))
                {
                    table.Load(reader);
                }
                return table;
            }
        }

        /// <summary>
        /// Blocking query for code that already runs on its own background thread
        /// (for example the dashboard monitor). Never call this from the UI thread.
        /// </summary>
        public static DataTable GetTable(string sql, params SqlParameter[] parameters)
        {
            using (SqlConnection con = new SqlConnection(ConnectionString))
            using (SqlCommand cmd = new SqlCommand(sql, con))
            {
                cmd.Parameters.AddRange(parameters);
                con.Open();

                DataTable table = new DataTable();
                using (SqlDataReader reader = cmd.ExecuteReader())
                {
                    table.Load(reader);
                }
                return table;
            }
        }

        public static async Task<object> GetValueAsync(string sql, params SqlParameter[] parameters)
        {
            using (SqlConnection con = new SqlConnection(ConnectionString))
            using (SqlCommand cmd = new SqlCommand(sql, con))
            {
                cmd.Parameters.AddRange(parameters);
                await con.OpenAsync();
                return await cmd.ExecuteScalarAsync();
            }
        }

        public static async Task<int> ExecuteAsync(string sql, params SqlParameter[] parameters)
        {
            using (SqlConnection con = new SqlConnection(ConnectionString))
            using (SqlCommand cmd = new SqlCommand(sql, con))
            {
                cmd.Parameters.AddRange(parameters);
                await con.OpenAsync();
                return await cmd.ExecuteNonQueryAsync();
            }
        }

        /// <summary>
        /// Disconnected data access using SqlDataAdapter.Fill() into a DataSet.
        /// </summary>
        public static Task<DataSet> GetDataSetAsync(string sql, string tableName, params SqlParameter[] parameters)
        {
            return Task.Run(() =>
            {
                using (SqlConnection con = new SqlConnection(ConnectionString))
                using (SqlCommand cmd = new SqlCommand(sql, con))
                using (SqlDataAdapter adapter = new SqlDataAdapter(cmd))
                {
                    cmd.Parameters.AddRange(parameters);
                    DataSet ds = new DataSet();
                    adapter.Fill(ds, tableName);
                    return ds;
                }
            });
        }

        /// <summary>
        /// Runs multiple SQL commands inside a single database transaction,
        /// committing on success and rolling back on any failure.
        /// </summary>
        public static async Task ExecuteTransactionAsync(Func<SqlConnection, SqlTransaction, Task> work)
        {
            using (SqlConnection con = new SqlConnection(ConnectionString))
            {
                await con.OpenAsync();
                using (SqlTransaction tx = con.BeginTransaction())
                {
                    try
                    {
                        await work(con, tx);
                        tx.Commit();
                    }
                    catch
                    {
                        try
                        {
                            tx.Rollback();
                        }
                        catch (Exception rollbackEx)
                        {
                            AppLog.Error("Transaction rollback failed", rollbackEx);
                        }
                        throw;
                    }
                }
            }
        }
    }
}
