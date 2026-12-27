using RabbitMQ.Client;
using System.Text.Json;

namespace ShopApis.Messaging
{
    public class RabbitMqPublisher : IMessagePublisher, IAsyncDisposable
    {
        readonly ConnectionFactory factory;
        readonly SemaphoreSlim gate = new(1, 1);
        IConnection? connection;

        public RabbitMqPublisher(IConfiguration config)
        {
            factory = new ConnectionFactory
            {
                HostName = config["RabbitMq:Host"]!,
                UserName = config["RabbitMq:Username"]!,
                Password = config["RabbitMq:Password"]!
            };
        }

        async Task<IConnection> GetConnectionAsync()
        {
            if (connection is { IsOpen: true }) return connection;
            await gate.WaitAsync();
            try
            {
                if (connection is not { IsOpen: true })
                    connection = await factory.CreateConnectionAsync();
                return connection;
            }
            finally { gate.Release(); }
        }

        public async Task PublishAsync<T>(string queue, T message)
        {
            var conn = await GetConnectionAsync();
            // one short-lived channel per publish keeps this thread-safe
            await using var channel = await conn.CreateChannelAsync();

            await channel.QueueDeclareAsync(queue, durable: true, exclusive: false, autoDelete: false);

            var body = JsonSerializer.SerializeToUtf8Bytes(message);
            var props = new BasicProperties { Persistent = true };   // survive broker restart

            await channel.BasicPublishAsync(exchange: "", routingKey: queue,
                mandatory: false, basicProperties: props, body: body);
        }

        public async ValueTask DisposeAsync()
        {
            if (connection != null) await connection.CloseAsync();
        }
    }
}
