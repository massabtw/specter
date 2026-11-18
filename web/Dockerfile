FROM node:20-alpine AS builder

WORKDIR /app

ARG NEXT_PUBLIC_SPECTER_API_URL=http://localhost:4400
ENV NEXT_PUBLIC_SPECTER_API_URL=${NEXT_PUBLIC_SPECTER_API_URL}

COPY package.json ./
RUN if [ -f package-lock.json ]; then npm ci; else npm install; fi

COPY . .
RUN npm run build

FROM node:20-alpine AS runner

WORKDIR /app
ENV NODE_ENV=production
ENV PORT=3000

COPY --from=builder /app/package.json ./package.json
COPY --from=builder /app/node_modules ./node_modules
COPY --from=builder /app/.next ./.next
COPY --from=builder /app/next.config.mjs ./next.config.mjs

EXPOSE 3000

CMD ["npm", "run", "start"]
