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

        public async Task SendAsync(string to, string subject,string htmlBody)
        {
            using var client = new SmtpClient(config["Smtp:Host"], config.GetValue<int>("Smtp:Port"))
            {
                EnableSsl = config.GetValue<bool>("Smtp:EnableSsl")
            };

            if (!string.IsNullOrEmpty(config["Smtp:Username"]))
            {
                client.Credentials = new NetworkCredential(config["Smtp:Username"], config["Smtp:Password"]);
            }

            using var message = new MailMessage(config["Smtp:From"]!, to, subject, htmlBody)
            {
                IsBodyHtml = true
            };
            await client.SendMailAsync(message);
        }
    }
}
