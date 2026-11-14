using System;
using System.ComponentModel.DataAnnotations;

namespace SportRental.Shared.Models
{
    public class CreateHoldRequest
    {
        [Required]
        public Guid ProductId { get; set; }

        [Range(1, int.MaxValue)]
        public int Quantity { get; set; } = 1;

        [Required]
        public DateTime StartDateUtc { get; set; }

        [Required]
        public DateTime EndDateUtc { get; set; }

        public int? TtlMinutes { get; set; }
        public Guid? CustomerId { get; set; }
        public string? SessionId { get; set; }
    }
}
