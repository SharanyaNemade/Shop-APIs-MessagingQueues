namespace ShopApis.Interface
{
    public interface IEmailSender
    {
        Task SendAsync(string to, string subject, string htmlbody);
    }
}
