# ALB access logs: per-request evidence (elb_status_code, path, target
# timings) for diagnosing gateway errors such as 504s. Previously disabled,
# so a 504 only surfaced as the CloudWatch HTTPCode_ELB_504_Count counter
# with no request-level detail.

# data.aws_caller_identity.current is declared in versions.tf.

resource "aws_s3_bucket" "alb_access_logs" {
  bucket = "vocabula-alb-access-logs-${data.aws_caller_identity.current.account_id}"
}

resource "aws_s3_bucket_public_access_block" "alb_access_logs" {
  bucket                  = aws_s3_bucket.alb_access_logs.id
  block_public_acls       = true
  block_public_policy     = true
  ignore_public_acls      = true
  restrict_public_buckets = true
}

locals {
  # ELB service account for eu-west-3 (Paris). Log delivery is authorized by
  # both the logdelivery service principal AND this regional account; using
  # only elasticloadbalancing.amazonaws.com fails with "Access Denied for
  # bucket" when enabling access_logs on the ALB.
  elb_service_account_eu_west_3 = "009996457667"
}

resource "aws_s3_bucket_policy" "alb_access_logs" {
  bucket = aws_s3_bucket.alb_access_logs.id
  policy = jsonencode({
    Version = "2012-10-17"
    Statement = [
      {
        Sid    = "AllowAlbLogDelivery"
        Effect = "Allow"
        Principal = {
          Service = "logdelivery.elasticloadbalancing.amazonaws.com"
          AWS     = "arn:aws:iam::${local.elb_service_account_eu_west_3}:root"
        }
        Action   = "s3:PutObject"
        Resource = "${aws_s3_bucket.alb_access_logs.arn}/alb/AWSLogs/${data.aws_caller_identity.current.account_id}/*"
        Condition = {
          StringEquals = { "aws:SourceAccount" = data.aws_caller_identity.current.account_id }
        }
      },
    ]
  })
}
