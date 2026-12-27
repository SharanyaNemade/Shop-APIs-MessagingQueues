// Messaging/LoginHistoryConsumer.cs
using Microsoft.EntityFrameworkCore;
using RabbitMQ.Client;
using RabbitMQ.Client.Events;
using ShopApis.Data;
using ShopApis.Models;
using System.Text.Json;
namespace ShopApis.Messaging
{
    public class LoginHistoryConsumer : BackgroundService
    {
        readonly IConfiguration config;
        readonly IServiceScopeFactory scopeFactory;
        readonly ILogger<LoginHistoryConsumer> logger;

        public LoginHistoryConsumer(IConfiguration config, IServiceScopeFactory scopeFactory,
                                    ILogger<LoginHistoryConsumer> logger)
        {
            this.config = config;
            this.scopeFactory = scopeFactory;
            this.logger = logger;
        }

        protected override async Task ExecuteAsync(CancellationToken stoppingToken)
        {
            var queue = config["RabbitMq:LoginQueue"]!;
            var factory = new ConnectionFactory
            {
                HostName = config["RabbitMq:Host"]!,
                UserName = config["RabbitMq:Username"]!,
                Password = config["RabbitMq:Password"]!
            };

            // keep retrying so the API still starts if RabbitMQ is down
            while (!stoppingToken.IsCancellationRequested)
            {
                try
                {
                    await using var connection = await factory.CreateConnectionAsync(stoppingToken);
                    await using var channel = await connection.CreateChannelAsync(cancellationToken: stoppingToken);

                    await channel.QueueDeclareAsync(queue, durable: true, exclusive: false,
                                                    autoDelete: false, cancellationToken: stoppingToken);
                    await channel.BasicQosAsync(0, 10, false, stoppingToken);

                    var consumer = new AsyncEventingBasicConsumer(channel);
                    consumer.ReceivedAsync += async (_, ea) =>
                    {
                        try
                        {
                            var msg = JsonSerializer.Deserialize<UserLoggedInMessage>(ea.Body.Span)!;

                            // DbContext is Scoped, so create a scope per message
                            using var scope = scopeFactory.CreateScope();
                            var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();

                            db.LoginHistories.Add(new LoginHistory
                            {
                                UserId = msg.UserId,
                                LoginTime = msg.LoginTime,
                                IpAddress = msg.IpAddress
                            });
                            await db.SaveChangesAsync();

                            await channel.BasicAckAsync(ea.DeliveryTag, false);   // done
                        }
                        catch (Exception ex)
                        {
                            logger.LogError(ex, "Failed to process login message");
                            await channel.BasicNackAsync(ea.DeliveryTag, false, requeue: false);
                        }
                    };

                    await channel.BasicConsumeAsync(queue, autoAck: false, consumer: consumer,
                                                    cancellationToken: stoppingToken);

                    await Task.Delay(Timeout.Infinite, stoppingToken);   // run until shutdown
                }
                catch (OperationCanceledException) { break; }
                catch (Exception ex)
                {
                    logger.LogWarning(ex, "RabbitMQ unavailable, retrying in 5 seconds");
                    await Task.Delay(TimeSpan.FromSeconds(5), stoppingToken);
                }
            }
        }
    }
}