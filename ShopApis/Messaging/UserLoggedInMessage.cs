namespace ShopApis.Messaging
{
    public class UserLoggedInMessage
    {
        public int UserId { get; set; }
        public DateTime LoginTime { get; set; }
        public string? IpAddress { get; set; }
    }
}
