namespace CrosswordServer.Models
{
    public class ChatMessage
    {

        public string Player { get; set; } = "";
        public string Text { get; set; } = "";
        public DateTime Time { get; set; }
        public string? Recipient { get; set; }
       // public string Id { get; set; }
        public string Id { get; set; } = "";
        public string? Token { get; set; }   // секрет админа, заполняется только для команд


    }
}
