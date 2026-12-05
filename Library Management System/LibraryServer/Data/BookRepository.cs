using System;
using System.Collections.Generic;
using System.Configuration;
using System.Data;
using System.Data.SqlClient;
using System.Threading;
using System.Threading.Tasks;

namespace LibraryServer.Data
{
    public sealed class BookRow
    {
        public int Id;
        public string Isbn = "";
        public string Title = "";
        public string Author = "";
        public int Copies;
        public int Available;   // copies on the shelf = Copies minus loans that are not returned yet
    }

    /// <summary>Where the server gets its book data from (the database in the real application).</summary>
    public interface IBookSource
    {
        Task<List<BookRow>> SearchAsync(string term, int limit, CancellationToken token);
        Task<List<BookRow>> FindByIsbnAsync(string isbn, CancellationToken token);
        Task<List<BookRow>> SnapshotAsync(CancellationToken token);
    }

    /// <summary>
    /// Reads book availability from the same SQL Server database (LibraryDB) the
    /// Library Management System uses, so the Server always answers with real data.
    /// </summary>
    public sealed class BookRepository : IBookSource
    {
        private const string BaseSql = @"
            SELECT b.BookID, ISNULL(b.ISBN, '') AS ISBN, b.Book_Name, b.Author, b.Copies,
                   b.Copies - (SELECT COUNT(*) FROM issue i
                               WHERE i.BookID = b.BookID AND i.Return_Date IS NULL) AS Available
            FROM books b";

        private readonly string connectionString;

        public BookRepository()
        {
            ConnectionStringSettings settings = ConfigurationManager.ConnectionStrings["LibraryDB"];
            if (settings == null || string.IsNullOrWhiteSpace(settings.ConnectionString))
                throw new ConfigurationErrorsException("The connection string \"LibraryDB\" is missing from App.config.");
            connectionString = settings.ConnectionString;
        }

        public Task<List<BookRow>> SearchAsync(string term, int limit, CancellationToken token)
        {
            string like = "%" + EscapeLike(term.Trim()) + "%";
            string isbnLike = "%" + EscapeLike(term.Replace("-", "").Replace(" ", "").Trim()) + "%";

            return QueryAsync(
                BaseSql + @"
                WHERE b.Book_Name LIKE @like ESCAPE '\' OR b.Author LIKE @like ESCAPE '\'
                   OR b.ISBN LIKE @isbn ESCAPE '\'
                ORDER BY b.Book_Name",
                token, limit,
                cmd =>
                {
                    cmd.Parameters.Add("@like", SqlDbType.NVarChar, 300).Value = like;
                    cmd.Parameters.Add("@isbn", SqlDbType.VarChar, 50).Value = isbnLike;
                });
        }

        public Task<List<BookRow>> FindByIsbnAsync(string isbn, CancellationToken token)
        {
            return QueryAsync(BaseSql + " WHERE b.ISBN = @isbn", token, 5,
                cmd => cmd.Parameters.Add("@isbn", SqlDbType.VarChar, 13).Value = isbn);
        }

        public Task<List<BookRow>> SnapshotAsync(CancellationToken token)
        {
            return QueryAsync(BaseSql, token, int.MaxValue, null);
        }

        private async Task<List<BookRow>> QueryAsync(string sql, CancellationToken token, int limit,
            Action<SqlCommand> addParameters)
        {
            List<BookRow> rows = new List<BookRow>();
            using (SqlConnection con = new SqlConnection(connectionString))
            using (SqlCommand cmd = new SqlCommand(sql, con))
            {
                cmd.CommandTimeout = 15;
                if (addParameters != null) addParameters(cmd);

                await con.OpenAsync(token).ConfigureAwait(false);
                using (SqlDataReader reader = await cmd.ExecuteReaderAsync(token).ConfigureAwait(false))
                {
                    while (rows.Count < limit && await reader.ReadAsync(token).ConfigureAwait(false))
                    {
                        BookRow row = new BookRow();
                        row.Id = reader.GetInt32(0);
                        row.Isbn = reader.GetString(1);
                        row.Title = reader.GetString(2);
                        row.Author = reader.GetString(3);
                        row.Copies = reader.GetInt32(4);
                        row.Available = Math.Max(0, reader.GetInt32(5));
                        rows.Add(row);
                    }
                }
            }
            return rows;
        }

        // % _ [ and \ have a special meaning inside LIKE, so they are escaped
        private static string EscapeLike(string text)
        {
            return text.Replace("\\", "\\\\").Replace("%", "\\%").Replace("_", "\\_").Replace("[", "\\[");
        }
    }
}
