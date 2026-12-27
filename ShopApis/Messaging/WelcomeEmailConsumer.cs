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
