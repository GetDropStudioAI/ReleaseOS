# The us stack (REOS-204). One provider, one region; there is no second provider block and no alias, so nothing here can be created elsewhere.
terraform {
  required_version = ">= 1.9.0"
  # State stays in the zone too. Values are filled in at init time (terraform init -backend-config=backend.hcl); nothing about a real account is committed.
  backend "s3" {}
}

provider "aws" {
  region = var.aws_region
  default_tags {
    tags = { ResidencyZone = "us" }
  }
}

variable "aws_region" {
  type    = string
  default = "us-east-1"
  validation {
    condition     = startswith(var.aws_region, "us-")
    error_message = "The us stack runs in a us- region only."
  }
}

variable "image" {
  type = string
}

variable "certificate_arn" {
  type = string
}

variable "active_color" {
  type    = string
  default = "blue"
}

module "region" {
  source          = "../../modules/region"
  residency_zone  = "us"
  aws_region      = var.aws_region
  name            = "reos-us"
  image           = var.image
  certificate_arn = var.certificate_arn
  active_color    = var.active_color
  vpc_cidr        = "10.40.0.0/16"
  enable_cdn      = true
}

output "database_endpoint" {
  value = module.region.database_endpoint
}

output "load_balancer_dns_name" {
  value = module.region.load_balancer_dns_name
}
