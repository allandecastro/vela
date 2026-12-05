namespace Vela.DocSamples.Models
{
    using System;
    using Microsoft.Xrm.Sdk;
    using Microsoft.Xrm.Sdk.Client;

    // A minimal early-bound model, the shape `vela models` generates.
    [EntityLogicalName(EntityLogicalNameValue)]
    public sealed class Task : Entity
    {
        public const string EntityLogicalNameValue = "task";

        public Task()
            : base(EntityLogicalNameValue)
        {
        }

        [AttributeLogicalName("activityid")]
        public override Guid Id
        {
            get => base.Id;
            set => base.Id = value;
        }

        [AttributeLogicalName("subject")]
        public string Subject
        {
            get => GetAttributeValue<string>("subject");
            set => SetAttributeValue("subject", value);
        }

        [AttributeLogicalName("regardingobjectid")]
        public EntityReference RegardingObjectId
        {
            get => GetAttributeValue<EntityReference>("regardingobjectid");
            set => SetAttributeValue("regardingobjectid", value);
        }
    }
}
