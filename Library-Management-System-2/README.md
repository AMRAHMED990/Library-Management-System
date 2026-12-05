# Library Management System

## Project Description

A Windows Forms (C#, .NET Framework 4.7.2) application for running a library, backed by SQL Server.
It manages books, members, librarians, loans (issue and return) and fines, with search, validation,
database transactions, a dashboard with a GDI+ chart, and reports that export to CSV.

The latest version adds two things, both integrated into the real project:

* **Multithreading and asynchronous programming**: a background *Member fine analysis*, a live dashboard monitor thread, and thread-safe logging.
* **A TCP Client/Server module**: a *Library Server* that answers book-availability requests from the same database and pushes notifications, and a *Library Client* that queries it.

The solution contains three projects:

| Project | Type | Purpose |
|---|---|---|
| `Library Manegement System` | WinForms | The main application (login, books, members, issue/return, fines, reports, fine analysis, network page) |
| `LibraryServer` | WinForms | TCP server (`TcpListener`), reads availability from SQL Server |
| `LibraryClient` | WinForms | TCP client (`TcpClient`) |

`Shared\NetShared.cs` (message framing, error messages, thread-safe UI helper) is linked into all three projects.

## Building and Running

Requirements: Visual Studio 2019/2022 with the **.NET desktop development** workload, .NET Framework 4.7.2 targeting pack, and SQL Server (Express or LocalDB).

1. Open `Library Management System\Library Manegement System.sln` in Visual Studio.
2. Set up the database (next section).
3. Choose **Build > Build Solution** (this builds all three projects).
4. Run the main application: right-click `Library Manegement System` > **Set as Startup Project**, then press **F5**.
   Sign in with `admin` / `admin123` (or `subadmin` / `subadmin123`).

To run the server and client together with the main application: **Solution > Properties > Common Properties > Startup Project > Multiple startup projects**, and set all three to *Start*.
You can also start them from inside the main application: sidebar **Network** > *Start Library Server* / *Open Library Client* (after one full build).

## Database Setup

1. Open `Database\schema.sql` in SQL Server Management Studio and press **Execute**, or run:
   `sqlcmd -S .\SQLEXPRESS -E -i Database\schema.sql`
   (this creates `LibraryDB` with all tables and demo data; re-running it resets the database).
2. Check the connection string. It exists in **two** files and both must point to your SQL Server:
   * `Library Manegement System\App.config` (main application)
   * `LibraryServer\App.config` (server)

   Default: `Data Source=.\SQLEXPRESS;Initial Catalog=LibraryDB;Integrated Security=True`.
   For LocalDB use `(localdb)\MSSQLLocalDB`.

## Starting the Server

1. Run `LibraryServer` (or use the main application: **Network > Start Library Server**).
2. Keep the default port **9000** (or type another one between 1 and 65535).
3. Press **Start Server**. The status changes to *Listening on port 9000* and the log shows *Server Started* and *Server Listening*.
4. The server window lists the connected clients, shows the live log, and lets you **broadcast** a message to all clients or send one to the selected client.
5. **Stop Server** informs the clients, closes all connections and stops the listener. The server can be started again afterwards. Closing the window also stops it safely.

If Windows Firewall asks, allow the server on private networks so other computers can connect.

## Connecting the Client

1. Run `LibraryClient` (or **Network > Open Library Client**).
2. Enter the server address and port (see below) and your name, then press **Connect**.
3. Use **Search books** (title, author or ISBN), **Check ISBN**, **Ping server**, or **Send message** (the server echoes it back).
4. Availability changes made in the main application (a book is issued or returned) arrive automatically in *Notifications from the library*, and broadcasts from the server appear there too.
5. **Disconnect** closes the connection; press **Connect** again to reconnect.

## IP Address and Port Configuration

| Setting | Value |
|---|---|
| Default port | `9000` (TCP) |
| Same computer | Address `127.0.0.1` (localhost / loopback) |
| Different computers | Address = the server computer's IPv4 address, shown at the top of the server window (for example `192.168.1.20`); both computers on the same network; port 9000 allowed in the firewall |
| Server listens on | all network interfaces (`IPAddress.Any`) |

To test with several clients, start `LibraryClient` more than once (up to 50 clients are accepted).

## Multithreading and Asynchronous Programming Features

* **Async database access**: every query uses `async`/`await` (`OpenAsync`, `ExecuteReaderAsync`, ...), and event handlers are `async`, so the UI never waits on the database. `Db.GetTableAsync` also has a cancellable version.
* **Member fine analysis** (sidebar *Fine analysis*): a long-running operation. Several worker `Task`s (`Task.Run`, 1 to 8 chosen by the user) process the members in parallel.
  * **Progress**: `IProgress<T>`/`Progress<T>` updates a `ProgressBar`, a percentage, a status line (*Ready, In progress, Completed, Cancelled, Failed*) and the results grid while it runs.
  * **Cancellation**: a **Cancel** button uses `CancellationTokenSource`/`CancellationToken`; workers stop cooperatively (`ThrowIfCancellationRequested`, `OperationCanceledException`), controls are restored, and the analysis can be started again. Leaving the page also cancels it.
  * **Synchronization**: the shared queue of members and the shared results/counters are protected with `lock`.
  * **Exception handling**: `try/catch/finally`; cancellation is handled separately from real errors; a failing worker cancels the others; the UI is always restored.
  * The optional *Pause per member* setting (default 250 ms, set 0 for full speed) only slows each worker with `Task.Delay` so the progress and cancellation can be watched on the small demo database.
  * **Export CSV** writes the results on a background `Task.Run`.
* **Dashboard live monitor**: a dedicated `Thread` (background) refreshes the dashboard numbers every 15 seconds and hands the values to the UI with `InvokeRequired` + `BeginInvoke`. It stops when the page is closed.
* **Thread-safe logging**: `AppLog` writes errors and events to `Logs\app.log` under a `lock`, because several threads log at the same time.
* The UI is never blocked: there is no `Thread.Sleep`, `.Wait()` or `.Result` on the UI thread, and cross-thread checking is never disabled.

## Network Application Features

* **Protocol**: text commands over TCP, UTF-8 encoded. Every message is **length-prefixed** (4-byte length + payload), so individual messages are recognised in the TCP byte stream. Fields are separated by `|` and escaped.
* **Server** (`TcpListener`, `Start()`, `AcceptTcpClientAsync()`, `Stop()`): accepts many clients, each handled independently by its own `Task` with an asynchronous receive loop (`ReadAsync`/`WriteAsync` on `NetworkStream`).
  * `SEARCH`/`CHECK`: book availability read live from the SQL Server database (copies minus loans not yet returned).
  * `MSG`: the server logs it and answers with an echo/confirmation. `PING`/`PONG`.
  * **Notifications**: the server checks the database every few seconds and sends an `AVAILABILITY` message to all clients when a book is issued or returned in the main application. The operator can also **broadcast** a message or send one to a selected client.
  * **Synchronization**: the list of connected clients is protected with `lock`; each connection has a write lock (`SemaphoreSlim`) so concurrent writes cannot corrupt the stream; message counters use `Interlocked`.
  * **Graceful shutdown**: `CancellationTokenSource`, listener stopped, clients told (`SHUTDOWN`), connections closed, Tasks awaited, resources released. Restart and reconnect both work.
  * Activity log: *Server Started, Listening, Client Connected, Message Received/Sent, Client Disconnected, Network Error, Server Stopped*.
* **Client** (`TcpClient`, `ConnectAsync()`, `GetStream()`): connect and disconnect, continuous asynchronous receive loop (server pushes are shown without freezing the window), detection of server shutdown or lost connection, reconnect.
* **Validation**: empty address, invalid port, empty name, empty message, sending without a connection, starting a server that is already running, connecting when already connected, malformed ISBN, oversize frames. Buttons are enabled or disabled to match the connection state.
* **Exception handling**: `SocketException`, `IOException`, `TimeoutException`, `OperationCanceledException` are mapped to clear messages (server not running, wrong address or port, port already in use, connection lost, server shut down, ...), and the GUI is restored afterwards.
* **Thread-safe GUI**: background network tasks update the windows only through `UiThread.Post` (`InvokeRequired` + `BeginInvoke`).
* **Integration**: the **Network** page in the main application starts the server/client and checks whether a server is online (an asynchronous TCP probe).

## Quick Test Checklist

1. Start the server, then two clients. Both appear in the server's client list.
2. In a client search `clean`; the grid shows copies and how many are on the shelf.
3. In the main application issue or return a book, and within a few seconds both clients get a notification.
4. Broadcast a message from the server; both clients receive it.
5. Close one client; the other keeps working. Stop the server; the clients show that the server shut down. Start it again and reconnect.
6. Fine analysis: press Start, move the window and use other pages while it runs, press Cancel, then Start again.
