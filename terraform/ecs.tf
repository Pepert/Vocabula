resource "aws_ecs_cluster" "vocabula" {
  name = "vocabula"

  tags = {
    name = "vocabula"
  }
}

# Execution role: used by the ECS agent to pull the image, write logs and
# read the Secrets Manager secret before starting the container.
resource "aws_iam_role" "task_execution" {
  name = "vocabula-task-execution"

  assume_role_policy = jsonencode({
    Version = "2012-10-17"
    Statement = [
      {
        Effect = "Allow"
        Principal = {
          Service = "ecs-tasks.amazonaws.com"
        }
        Action = "sts:AssumeRole"
      }
    ]
  })
}

resource "aws_iam_role_policy_attachment" "task_execution" {
  role       = aws_iam_role.task_execution.name
  policy_arn = "arn:aws:iam::aws:policy/service-role/AmazonECSTaskExecutionRolePolicy"
}

resource "aws_iam_role_policy" "task_execution_secrets" {
  name = "read-vocabula-secret"
  role = aws_iam_role.task_execution.id

  policy = jsonencode({
    Version = "2012-10-17"
    Statement = [
      {
        Effect = "Allow"
        Action = [
          "secretsmanager:DescribeSecret",
          "secretsmanager:GetSecretValue"
        ]
        Resource = [
          aws_secretsmanager_secret.vocabula.arn,
          "${aws_secretsmanager_secret.vocabula.arn}:*"
        ]
      }
    ]
  })
}

# Task role: what the application itself can do. Empty for now; add policies
# here later if the app ever needs AWS APIs (e.g. S3 uploads).
resource "aws_iam_role" "task" {
  name = "vocabula-task"

  assume_role_policy = jsonencode({
    Version = "2012-10-17"
    Statement = [
      {
        Effect = "Allow"
        Principal = {
          Service = "ecs-tasks.amazonaws.com"
        }
        Action = "sts:AssumeRole"
      }
    ]
  })
}

# In-app account deletion (App Store review / GDPR requirement): the API
# resolves the Cognito username from the user's sub and deletes the identity
# there. The runtime task role gets exactly these two permissions and
# nothing else.
resource "aws_iam_role_policy" "task_account_deletion" {
  name = "delete-cognito-users"
  role = aws_iam_role.task.id

  policy = jsonencode({
    Version = "2012-10-17"
    Statement = [
      {
        Effect = "Allow"
        Action = [
          "cognito-idp:ListUsers",
          "cognito-idp:AdminDeleteUser"
        ]
        Resource = aws_cognito_user_pool.vocabula.arn
      }
    ]
  })
}

resource "aws_cloudwatch_log_group" "vocabula_api" {
  name              = "/ecs/vocabula-api"
  retention_in_days = 14
}

resource "aws_ecs_task_definition" "vocabula_api" {
  family                   = "vocabula-api"
  requires_compatibilities = ["FARGATE"]
  network_mode             = "awsvpc"
  cpu                      = 256
  # 2 GB: the extract endpoint base64-encodes every uploaded image into an
  # in-memory JSON body; 10 images in parallel needs several hundred MB of
  # transient allocations and OOMed the 512 MB task (GC heap hard limit is
  # 75% of the container limit, so the crash fires even earlier).
  memory = 2048
  runtime_platform {
    cpu_architecture = "ARM64"
  }

  execution_role_arn = aws_iam_role.task_execution.arn
  task_role_arn      = aws_iam_role.task.arn

  container_definitions = jsonencode([
    {
      name      = "vocabula-api"
      image     = "${aws_ecr_repository.vocabula_api.repository_url}:${var.image_tag}"
      essential = true

      portMappings = [
        {
          containerPort = 8080
          protocol      = "tcp"
        }
      ]

      environment = [
        {
          name  = "ASPNETCORE_ENVIRONMENT"
          value = "Production"
        },
        {
          name  = "AUTHENTICATION__COGNITO__AUTHORITY"
          value = "https://cognito-idp.${var.aws_region}.amazonaws.com/${aws_cognito_user_pool.vocabula.id}"
        },
        {
          name  = "AUTHENTICATION__COGNITO__APPCLIENTID"
          value = aws_cognito_user_pool_client.vocabula_app.id
        },
        {
          name  = "AUTHENTICATION__COGNITO__USERPOOLID"
          value = aws_cognito_user_pool.vocabula.id
        },
        {
          name  = "COMIC_RENDERER_PROVIDER"
          value = var.comic_renderer_provider
        }
      ]

      secrets = [
        {
          name      = "MISTRAL_API_KEY"
          valueFrom = "${aws_secretsmanager_secret.vocabula.arn}:MISTRAL_API_KEY::"
        },
        {
          name      = "ANIFUSION_API_KEY"
          valueFrom = "${aws_secretsmanager_secret.vocabula.arn}:ANIFUSION_API_KEY::"
        },
        {
          name      = "OPENAI_API_KEY"
          valueFrom = "${aws_secretsmanager_secret.vocabula.arn}:OPENAI_API_KEY::"
        },
        {
          name      = "ConnectionStrings__VocabulaDb"
          valueFrom = "${aws_secretsmanager_secret.vocabula.arn}:ConnectionStrings__VocabulaDb::"
        }
      ]

      logConfiguration = {
        logDriver = "awslogs"
        options = {
          awslogs-group         = aws_cloudwatch_log_group.vocabula_api.name
          awslogs-region        = var.aws_region
          awslogs-stream-prefix = "vocabula-api"
        }
      }
    }
  ])

  tags = {
    name = "vocabula-api"
  }
}
