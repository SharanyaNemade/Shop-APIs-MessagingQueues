# ShopApis: RabbitMQ Messaging (Login History and Welcome Email)

An ASP.NET Core 8 Web API (EF Core, SQL Server, JWT) that uses **RabbitMQ** to move slow, non-critical work out of the HTTP request.

| Event | Queue | Consumer | Work done in the background |
|---|---|---|---|
| User logs in | `user-logged-in` | `LoginHistoryConsumer` | Saves a row in `LoginHistories` |
| User registers | `user-registered` | `WelcomeEmailConsumer` | Sends a welcome email |

This document covers the **welcome email on register** feature (a second queue and a second consumer), the environment setup needed to run it, how to verify it, and the problems we hit along the way.

---

## Table of contents

1. [Aim of the feature](#1-aim-of-the-feature)
2. [Architecture](#2-architecture)
3. [Tech stack](#3-tech-stack)
4. [Environment setup (Windows, no Docker)](#4-environment-setup-windows-no-docker)
5. [Project structure](#5-project-structure)
6. [Implementation, step by step](#6-implementation-step-by-step)
7. [RabbitMQ terms used](#7-rabbitmq-terms-used)
8. [Running and testing](#8-running-and-testing)
9. [Reading the RabbitMQ dashboard](#9-reading-the-rabbitmq-dashboard)
10. [Troubleshooting](#10-troubleshooting)
11. [Known limitations and next steps](#11-known-limitations-and-next-steps)

---

## 1. Aim of the feature

Without a queue, registration does everything inside the request:

```
Register -> save user -> send email (1 to 5 seconds, can fail) -> return token
```

The user waits for the mail server, and if the mail server is down, registration fails even though the account was already created. Sending the email is a side job and should not decide whether registration succeeds.

With a queue:

```
Register -> save user -> publish a message -> return token (fast)
                              |
                   a background consumer sends the email
```

### What this demonstrates

- **Decoupling:** the API does not know how the email is sent.
- **Failure isolation:** if SMTP is down, registration still works.
- **A repeatable pattern:** one event, one queue, one consumer. A new feature is a new queue and consumer, not a change to the core flow.
- **Dependency injection with background services:** `IEmailSender` is an interface, so SMTP can be swapped for SendGrid without touching the consumer.
- **Configuration-driven code:** queue names and SMTP settings come from `appsettings.json`.

---

## 2. Architecture

```mermaid
sequenceDiagram
    participant C as Client (Swagger)
    participant A as AuthService
    participant DB as SQL Server
    participant R as RabbitMQ (user-registered)
    participant W as WelcomeEmailConsumer
    participant S as SMTP server

    C->>A: POST /api/auth/register
    A->>DB: Save user
    A->>R: Publish UserRegisteredMessage
    A-->>C: 201 Created + JWT (does not wait for the email)
    R->>W: Deliver message
    W->>S: Send welcome email
    W->>R: Ack (message deleted)
```

Login history follows the same shape with `user-logged-in` and `LoginHistoryConsumer`, which inserts into `LoginHistories` instead of sending an email.

### Who is who

| Part | Registered in `Program.cs` | Role |
|---|---|---|
| `RabbitMqPublisher` | `AddSingleton<IMessagePublisher, RabbitMqPublisher>()` | Publisher: sends messages |
| `LoginHistoryConsumer` | `AddHostedService<LoginHistoryConsumer>()` | Consumer: saves login history |
| `WelcomeEmailConsumer` | `AddHostedService<WelcomeEmailConsumer>()` | Consumer: sends the welcome email |

---

## 3. Tech stack

| Component | Version / note |
|---|---|
| .NET | 8 |
| EF Core + SqlServer provider | 8.0.x (EF 10.x packages do not install on net8.0) |
| RabbitMQ Server | 4.4.1 |
| Erlang/OTP | 29 (runtime that RabbitMQ needs) |
| `RabbitMQ.Client` (NuGet) | 7.3.0 (fully async API) |
| Email | `System.Net.Mail` (built in), tested with smtp4dev |
| Auth | JWT bearer, BCrypt password hashing |

---

## 4. Environment setup (Windows, no Docker)

### How the pieces connect

| Piece | What it is | Installed how |
|---|---|---|
| **Erlang** | Runtime (engine) that RabbitMQ runs on. You never start it yourself | Windows installer, once per machine |
| **RabbitMQ Server** | The broker that stores queues and delivers messages. Runs as a Windows service | Windows installer, once per machine |
| **RabbitMQ.Client** | C# library your code uses to talk to the broker | NuGet, once per project |

```
ShopApis (RabbitMQ.Client) --port 5672--> RabbitMQ Server (runs on Erlang)
Browser                    --port 15672-> Management dashboard
```

### Install order

1. **Erlang**: download the Windows installer from <https://www.erlang.org/downloads> and keep the defaults. Check that the version is supported by your RabbitMQ release: <https://www.rabbitmq.com/docs/which-erlang>.
2. Verify in a **new** Command Prompt:

   ```bash
   erl
   ```

   A banner and a `1>` prompt means it works. Exit with `q().` (with the dot). If `erl` is not recognized, add `C:\Program Files\Erlang OTP\bin` to the system **Path** and set `ERLANG_HOME` to `C:\Program Files\Erlang OTP`, then open a new window.
3. **RabbitMQ Server**: run `rabbitmq-server-4.4.1.exe` as Administrator. Keep **RabbitMQ Service** and **Start Menu Shortcuts** ticked.
4. Enable the management dashboard. In **RabbitMQ Command Prompt (sbin dir)**, run as Administrator:

   ```bash
   rabbitmq-plugins enable rabbitmq_management
   ```

5. Restart the service:

   ```bash
   net stop RabbitMQ
   net start RabbitMQ
   ```

6. Open <http://localhost:15672> and log in with `guest` / `guest`. This works from localhost only.

### Starting everything each day

RabbitMQ is a Windows service and normally starts with Windows.

1. Open `services.msc` and confirm **RabbitMQ** is **Running** (or run `net start RabbitMQ` as Administrator).
2. Wait about 30 seconds, then open <http://localhost:15672>.
3. Start the fake mail server (see below) and run the API.

### Fake SMTP server for testing

Nothing real is sent while you test:

```bash
dotnet tool install -g Rnwood.Smtp4dev
smtp4dev
```

Open the web page that smtp4dev prints to see received emails.

### NuGet packages

```bash
dotnet add package RabbitMQ.Client --version 7.3.0
```

No package is needed for email, because `System.Net.Mail` ships with .NET.

---

## 5. Project structure

```
ShopApis
├── Controllers
│   └── AuthController.cs
├── Data
│   └── ApplicationDbContext.cs
├── DTOs
├── Interface
│   ├── IAuthService.cs
│   └── IEmailSender.cs               <- new
├── Messaging
│   ├── IMessagePublisher.cs
│   ├── RabbitMqPublisher.cs
│   ├── UserLoggedInMessage.cs
│   ├── LoginHistoryConsumer.cs
│   ├── UserRegisteredMessage.cs      <- new
│   └── WelcomeEmailConsumer.cs       <- new
├── Models
├── Service
│   ├── AuthService.cs                <- changed
│   └── SmtpEmailSender.cs            <- new
├── appsettings.json                  <- changed
└── Program.cs                        <- changed
```

**Not needed for this feature:** no EF migration (the queue lives in RabbitMQ, not SQL Server), no `DTOMapping` entry (the message is a plain class), no new controller, and no new NuGet package beyond `RabbitMQ.Client`.

---

## 6. Implementation, step by step

### Step 1: `appsettings.json`

Add `RegisterQueue` beside `LoginQueue`, and a new `Smtp` section:

```json
"RabbitMq": {
  "Host": "localhost",
  "Username": "guest",
  "Password": "guest",
  "LoginQueue": "user-logged-in",
  "RegisterQueue": "user-registered"
},
"Smtp": {
  "Host": "localhost",
  "Port": 25,
  "EnableSsl": false,
  "Username": "",
  "Password": "",
  "From": "noreply@shopapis.com"
}
```

| Smtp key | Meaning |
|---|---|
| `Host`, `Port` | Mail server address (`localhost`, `25` for smtp4dev) |
| `EnableSsl` | Encrypt the connection (needed for Gmail, not for smtp4dev) |
| `Username`, `Password` | Mail server login (empty for smtp4dev) |
| `From` | Sender address shown on the email |

For real mail through Gmail, use `smtp.gmail.com`, port `587`, `EnableSsl: true` and a Google **App Password**.

> **Security:** never commit real secrets (`Jwt:Key`, SMTP password, admin seed password, `guest` credentials on a real server). Use [.NET User Secrets](https://learn.microsoft.com/aspnet/core/security/app-secrets) locally and environment variables in production.

### Step 2: `Messaging/UserRegisteredMessage.cs`

The "note" that travels through the queue. It carries only what the consumer needs, so the consumer does not have to query the database. It never contains a password or a hash.

```csharp
namespace ShopApis.Messaging
{
    public class UserRegisteredMessage
    {
        public int UserId { get; set; }
        public string Username { get; set; } = string.Empty;
        public string Email { get; set; } = string.Empty;
        public DateTime RegisteredAt { get; set; }
    }
}
```

### Step 3: `Interface/IEmailSender.cs`

A contract with one method. The consumer asks for "an email to be sent" without knowing how.

```csharp
namespace ShopApis.Interface
{
    public interface IEmailSender
    {
        Task SendAsync(string to, string subject, string htmlBody);
    }
}
```

### Step 4: `Service/SmtpEmailSender.cs`

The real implementation, reading its settings from configuration.

```csharp
using ShopApis.Interface;
using System.Net;
using System.Net.Mail;

namespace ShopApis.Service
{
    public class SmtpEmailSender : IEmailSender
    {
        IConfiguration config;
        public SmtpEmailSender(IConfiguration config)
        {
            this.config = config;
        }

        public async Task SendAsync(string to, string subject, string htmlBody)
        {
            using var client = new SmtpClient(config["Smtp:Host"], config.GetValue<int>("Smtp:Port"))
            {
                EnableSsl = config.GetValue<bool>("Smtp:EnableSsl")
            };

            if (!string.IsNullOrEmpty(config["Smtp:Username"]))
                client.Credentials = new NetworkCredential(config["Smtp:Username"], config["Smtp:Password"]);

            using var message = new MailMessage(config["Smtp:From"]!, to, subject, htmlBody)
            {
                IsBodyHtml = true
            };

            await client.SendMailAsync(message);
        }
    }
}
```

### Step 5: `Messaging/WelcomeEmailConsumer.cs` (the second consumer)

A `BackgroundService` that waits for messages in `user-registered` and sends the email.

```csharp
using RabbitMQ.Client;
using RabbitMQ.Client.Events;
using ShopApis.Interface;
using System.Text;
using System.Text.Json;

namespace ShopApis.Messaging
{
    public class WelcomeEmailConsumer : BackgroundService
    {
        IConfiguration config;
        IEmailSender emailSender;
        ILogger<WelcomeEmailConsumer> logger;

        public WelcomeEmailConsumer(IConfiguration config, IEmailSender emailSender,
                                    ILogger<WelcomeEmailConsumer> logger)
        {
            this.config = config;
            this.emailSender = emailSender;
            this.logger = logger;
        }

        protected override async Task ExecuteAsync(CancellationToken stoppingToken)
        {
            var queue = config["RabbitMq:RegisterQueue"]!;

            while (!stoppingToken.IsCancellationRequested)
            {
                try
                {
                    var factory = new ConnectionFactory
                    {
                        HostName = config["RabbitMq:Host"],
                        UserName = config["RabbitMq:Username"],
                        Password = config["RabbitMq:Password"]
                    };

                    await using var connection = await factory.CreateConnectionAsync(stoppingToken);
                    await using var channel = await connection.CreateChannelAsync(cancellationToken: stoppingToken);

                    await channel.QueueDeclareAsync(queue, durable: true, exclusive: false,
                        autoDelete: false, arguments: null, cancellationToken: stoppingToken);
                    await channel.BasicQosAsync(0, 10, false, stoppingToken);

                    var consumer = new AsyncEventingBasicConsumer(channel);
                    consumer.ReceivedAsync += async (sender, ea) =>
                    {
                        try
                        {
                            var json = Encoding.UTF8.GetString(ea.Body.ToArray());
                            var msg = JsonSerializer.Deserialize<UserRegisteredMessage>(json)!;

                            await emailSender.SendAsync(
                                msg.Email,
                                "Welcome to ShopApis",
                                $"<h3>Hi {msg.Username},</h3><p>Your account was created on {msg.RegisteredAt:dd MMM yyyy HH:mm} UTC. Welcome aboard!</p>");

                            await channel.BasicAckAsync(ea.DeliveryTag, false, stoppingToken);
                        }
                        catch (Exception ex)
                        {
                            logger.LogError(ex, "Welcome email failed");
                            await channel.BasicNackAsync(ea.DeliveryTag, false, false, stoppingToken);
                        }
                    };

                    await channel.BasicConsumeAsync(queue, autoAck: false, consumer, stoppingToken);
                    await Task.Delay(Timeout.Infinite, stoppingToken);
                }
                catch (OperationCanceledException) { }
                catch (Exception ex)
                {
                    logger.LogWarning(ex, "RabbitMQ unavailable, retrying in 5 seconds");
                    await Task.Delay(TimeSpan.FromSeconds(5), stoppingToken);
                }
            }
        }
    }
}
```

| Part | Meaning |
|---|---|
| `: BackgroundService` | Runs for the whole life of the app |
| `while` loop with retry | If RabbitMQ is down, waits 5 seconds and tries again |
| `QueueDeclareAsync(durable: true)` | Creates the queue if needed, and it survives a broker restart |
| `BasicQosAsync(0, 10, false)` | Hold at most 10 unacknowledged messages at once |
| `ReceivedAsync` | Runs each time a message arrives |
| `BasicAckAsync` | "Email sent, delete the message" |
| `BasicNackAsync(requeue: false)` | "It failed, do not retry forever" (the message is dropped) |
| `autoAck: false` | The message is deleted only after the ack, so a crash does not lose it |

### Step 6: `Service/AuthService.cs`: publish inside `RegisterAsync`

Add the block after saving the user and before returning the token. `AuthService` already receives `IMessagePublisher`, so the constructor does not change.

```csharp
db.Users.Add(user);
await db.SaveChangesAsync();

try
{
    await publisher.PublishAsync(config["RabbitMq:RegisterQueue"]!, new UserRegisteredMessage
    {
        UserId = user.Id,
        Username = user.Username,
        Email = user.Email,
        RegisteredAt = user.CreatedAt
    });
}
catch (Exception)
{
    // Registration must succeed even if RabbitMQ is down; the welcome email is a side effect.
}

return BuildResponse(user);
```

- **Why after saving:** the user must exist before it is announced.
- **Why `try/catch`:** without it, a RabbitMQ outage would make registration return 500 even though the user is already saved.

### Step 7: `Program.cs`: two registrations before `builder.Build()`

```csharp
builder.Services.AddSingleton<IEmailSender, SmtpEmailSender>();
builder.Services.AddHostedService<WelcomeEmailConsumer>();
```

- Without the first line, the app fails at startup with "unable to resolve IEmailSender".
- Without the second line, registration works but nobody reads the queue, so no email is sent and **Ready** grows in the dashboard.

> **Name clash:** `Microsoft.AspNetCore.Identity.UI.Services` also defines an `IEmailSender`. Do not import that namespace in files that use ours. If the clash keeps coming back, rename ours to `IMailService`.

---

## 7. RabbitMQ terms used

| Term | Plain meaning | Restaurant version |
|---|---|---|
| Producer / Publisher | Code that sends messages | The waiter who writes the note |
| Consumer | Code that receives messages and does the work | The cook |
| Broker | The server that stores and delivers messages | The kitchen system |
| Message | The data being sent | The order note |
| Queue | A line where messages wait | The rail where notes hang |
| Exchange | Router that decides which queue gets a message | The host who sorts the notes |
| Routing key | Label used by the exchange | The station name on the note |
| Connection | Long-lived TCP link between app and broker | The phone line |
| Channel | A lightweight lane inside a connection | One call on that line |
| Ready | Waiting in the queue | The note is on the rail |
| Unacked | Delivered but not yet confirmed | The cook holds the note and is still cooking |
| Ack | "Done, delete it" | The cook tears up the note |
| Nack | "I failed" | The cook says "I can't make this" |
| Prefetch (QoS) | Max unacked messages a consumer may hold | The cook holds at most 10 notes |
| Durable queue | Survives a broker restart | The rail stays after closing |
| Persistent message | Saved to disk | The note is written in ink |
| Dead-letter queue (DLQ) | Where failed messages are kept | A "problem orders" tray |
| Erlang | The runtime RabbitMQ needs | The electricity that powers the kitchen |

This project uses the **default exchange**, where the routing key equals the queue name, with **point-to-point** delivery (each message goes to exactly one consumer).

---

## 8. Running and testing

1. Make sure the **RabbitMQ** service is running and the dashboard opens.
2. Start **smtp4dev**.
3. Run the API (F5). Both consumers start with the app.
4. In Swagger, call `POST /api/auth/register`:

   ```json
   {
     "username": "rahul",
     "email": "rahul@example.com",
     "password": "Rahul@1234",
     "confirmPassword": "Rahul@1234"
   }
   ```

5. Open the smtp4dev page. The welcome email appears within a second or two.
6. In the RabbitMQ dashboard, `user-registered` shows a short blip in its message rates.

### Failure-isolation experiment

1. Stop smtp4dev, then register another user. **Registration still succeeds.**
2. Comment out `AddHostedService<WelcomeEmailConsumer>()` and restart. Register users and watch **Ready** grow on `user-registered`. Messages wait safely in the queue.
3. Uncomment the line and restart. The queue drains and the emails are sent.

> Put the line back afterwards. While it is commented out, no emails are sent.

---

## 9. Reading the RabbitMQ dashboard

Healthy state with both features running:

| Dashboard item | Value | Why |
|---|---|---|
| Queues | 2 | `user-logged-in`, `user-registered` |
| Consumers | 2 | `LoginHistoryConsumer`, `WelcomeEmailConsumer` |
| Connections | 3 | 1 publisher + 1 per consumer |
| Channels | 2 | One open channel per consumer (the publisher opens a short channel only while publishing) |
| Ready / Unacked / Total | 0 / 0 / 0 | Nothing is waiting |

Rules of thumb:

- **Consumers** = number of `AddHostedService<...Consumer>()` lines.
- **Connections** = consumers + 1 (the publisher).
- **Channels (idle)** = number of consumers.

### Why a single login looks like one small spike

The graph covers the last minute and updates about every 5 seconds. On a normal login the publish, delivery and ack all happen within milliseconds, so they fall in the same slot and look like one blip. When a consumer starts and clears a backlog, the ack spike appears a few seconds away from the publish spike, so you see two.

---

## 10. Troubleshooting

| Symptom | Cause | Fix |
|---|---|---|
| `'erl' is not recognized` | Erlang is installed but not on PATH | Add `C:\Program Files\Erlang OTP\bin` to Path, set `ERLANG_HOME`, open a new window |
| `q().` gives "'q' is not recognized" | `q().` only works inside the Erlang shell (`1>` prompt) | In a normal Command Prompt, use `exit` or close the window |
| `rabbitmqctl status` fails | The service is stopped, still booting (wait about 30 seconds), the shell is not elevated, or the Erlang cookie differs | Run `net start RabbitMQ`, use an Administrator prompt, or copy `C:\Windows\System32\config\systemprofile\.erlang.cookie` to `%USERPROFILE%\.erlang.cookie` and restart the service |
| Dashboard page does not open | The management plugin is not enabled, or the service has not restarted | Run `rabbitmq-plugins enable rabbitmq_management`, then restart the service |
| Dashboard tab closes when you stop debugging | Visual Studio closes the browser window it launched | Open the dashboard in a separate browser window |
| Login returns 500 ("None of the specified endpoints were reachable") | RabbitMQ is not running | `net start RabbitMQ` |
| `CS0104 'IEmailSender' is ambiguous` | Both `ShopApis.Interface` and `Microsoft.AspNetCore.Identity.UI.Services` are imported | Remove `using Microsoft.AspNetCore.Identity.UI.Services;`, or use the full name, or rename the interface |
| `user-logged-in` shows Ready 2+ and Consumers is 1 | `LoginHistoryConsumer` is not running (its `AddHostedService` line is commented out or missing) | Make both `AddHostedService` lines active and restart. The waiting messages are processed |
| Registration works but no email | Consumer not registered, smtp4dev not running, or wrong `Smtp` settings | Check `Program.cs`, the SMTP host and port, and the Output window |
| Old login history rows show an older time than expected | `LoginTime` is stored in UTC | Convert to local time only when displaying (IST is UTC+5:30) |

---

## 11. Known limitations and next steps

| Limitation | Improvement |
|---|---|
| A failed email is nacked with `requeue: false`, so the message is **lost** | Add a **dead-letter queue**, plus a retry with delay |
| The login publish in `LoginAsync` is not wrapped in `try/catch`, so login returns 500 if RabbitMQ is down | Wrap it in `try/catch` and log the error |
| Re-delivered messages could send two emails or write two history rows | Make consumers **idempotent** |
| Secrets live in `appsettings.json` | Use User Secrets and environment variables |
| Both consumers run in the web app | Move them to a separate worker service for production |
| `System.Net.Mail.SmtpClient` is considered legacy | Consider MailKit |

Ideas for further queue-based features: order placed so stock is reduced, account lockout after failed logins, refresh tokens, and an admin endpoint to view login history.
