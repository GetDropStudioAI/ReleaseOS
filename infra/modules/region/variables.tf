variable "residency_zone" {
  description = "The residency zone this stack serves: us or eu. Every resource is created in a cloud region of this zone and nowhere else."
  type        = string
  validation {
    condition     = contains(["us", "eu"], var.residency_zone)
    error_message = "residency_zone must be us or eu."
  }
}

variable "aws_region" {
  description = "The cloud region of this stack. Must belong to the residency zone (us- for us, eu- for eu)."
  type        = string
  validation {
    condition     = can(regex("^[a-z]{2}-[a-z]+-[0-9]+$", var.aws_region))
    error_message = "aws_region must look like a cloud region name."
  }
}

variable "name" {
  description = "Name prefix for every resource, for example reos-eu."
  type        = string
}

variable "image" {
  description = "Container image of the API (digest-pinned), from this region's own registry."
  type        = string
}

variable "vpc_cidr" {
  type    = string
  default = "10.40.0.0/16"
}

variable "active_color" {
  description = "Blue/green: which stack takes traffic (blue or green). A deploy rolls the idle colour, runs the expand migration, shifts traffic, then the contract migration in a later release."
  type        = string
  default     = "blue"
  validation {
    condition     = contains(["blue", "green"], var.active_color)
    error_message = "active_color must be blue or green."
  }
}

variable "api_desired_count" {
  type    = number
  default = 2
}

variable "db_instance_class" {
  type    = string
  default = "db.m7g.large"
}

variable "db_allocated_storage_gb" {
  type    = number
  default = 100
}

variable "db_backup_retention_days" {
  description = "Automated backups with point-in-time restore; the restore stays in this region (no cross-region copy exists anywhere in this module)."
  type        = number
  default     = 14
}

variable "log_retention_days" {
  type    = number
  default = 90
}

variable "certificate_arn" {
  description = "ACM certificate (in this region) for the load balancer listener."
  type        = string
}

variable "enable_cdn" {
  description = "A CDN in front of the static web assets only (an S3 origin that holds no tenant data). Off by default in the EU stack: see docs/RESIDENCY.md section 6."
  type        = bool
  default     = false
}
